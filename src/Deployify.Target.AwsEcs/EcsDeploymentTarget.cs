using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// IDeploymentTarget implementation for AWS Elastic Container Service (ECS).
///
/// Output structure:
///   {outputDir}/
///     {service}.taskdef.json    ← ECS task definition (RegisterTaskDefinition shape)
///
/// Apply strategy:
///   1. Register task definition with ECS
///   2. Create or update the ECS service in the cluster
///
/// Requires the AWS CLI to be installed and configured.
/// Credentials are resolved via the standard AWS credential chain
/// (env vars → ~/.aws/credentials → instance profile → etc.).
/// </summary>
public sealed partial class EcsDeploymentTarget(
    IPublisher publisher,
    ILogger<EcsDeploymentTarget> logger)
    : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, IRolloutStrategyTarget, IResourceLifecycle, IServiceLogSource
{
    private readonly EcsTaskDefinitionGenerator _generator = new(logger);

    /// <summary>Process runner for the aws CLI; tests swap in a fake.</summary>
    internal IProcessRunner? Runner { get; init; }

    /// <summary>The service's CloudWatch Logs streams, through the aws CLI.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!await EcsCliClient.IsAvailableAsync(Runner ?? ProcessRunner.Default, ct))
        {
            throw new ServiceLogsException("Reading logs on ECS needs the AWS CLI (aws) on PATH.");
        }

        await foreach (var line in EcsLogs.ReadAsync(ClientFor(GetConfig(config)), query, () => DateTimeOffset.UtcNow, ct))
        {
            yield return line;
        }
    }

    private EcsCliClient ClientFor(EcsTargetConfig cfg, IReadOnlyList<EcsService>? services = null)
    {
        var client = new EcsCliClient(cfg, logger, Runner);
        foreach (var svc in services ?? [])
        {
            client.ServicePorts[svc.Name] = [.. svc.PortMappings.Where(p => p.Protocol == "tcp").Select(p => (p.Name, p.ContainerPort))];
            client.ServiceStrategies[svc.Name] = svc.Rollout;
        }

        if (services is not null)
        {
            foreach (var (name, lb) in EcsLoadBalancing.Resolve(services, cfg, WarnOnce))
            {
                client.ServiceLoadBalancers[name] = lb;
            }
        }

        return client;
    }

    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    private void WarnOnce(string message)
    {
        lock (_warned)
        {
            if (!_warned.Add(message))
            {
                return;
            }
        }

        logger.LogWarning("{Message}", message);
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends { get; } =
        [SecretBackendType.Ssm, SecretBackendType.SecretsManager];

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
    {
        var cfg = GetConfig(config);
        var client = new EcsCliClient(cfg, storeLogger, Runner);
        return config.Secrets.Backend == SecretBackendType.SecretsManager
            ? new SecretsManagerSecretStore(
                client, EcsTaskDefinitionGenerator.GeneratedParametersSecretName(cfg),
                client, EcsTaskDefinitionGenerator.GeneratedParametersPath(cfg))
            : new SsmSecretStore(client, EcsTaskDefinitionGenerator.GeneratedParametersPath(cfg));
    }

    private static bool UsesSecretsManager(EnvironmentConfig config)
        => config.Secrets.Backend == SecretBackendType.SecretsManager;

    /// <summary>
    /// SecretsManager backend: writes a service's secret env vars as one JSON secret, unless it
    /// already holds exactly them, and records each key's location and version in the state file.
    /// Returns the version the service's task definition must be pinned to, or null when it has no secrets.
    /// </summary>
    internal static async Task<SecretsManagerVersion?> SyncSecretsManagerAsync(
        EcsService svc, EnvironmentConfig config, EcsTargetConfig cfg, ISecretsManagerClient client, CancellationToken ct)
    {
        if (svc.SecretEnv.Count == 0)
        {
            return null;
        }

        var name = EcsTaskDefinitionGenerator.ServiceSecretName(cfg, svc.Name);
        var values = svc.SecretEnv.ToDictionary(
            kv => kv.Key, kv => new SensitiveValue(kv.Value.ToString()), StringComparer.Ordinal);
        var (version, _) = await SecretsManagerSecrets.PutIfChangedAsync(client, name, values, ct);
        foreach (var key in svc.SecretEnv.Keys)
        {
            config.Secrets.References[$"{svc.Name}/{key}"] = new SecretReference
            {
                Backend = SecretBackendType.SecretsManager,
                Location = name,
                Key = key,
                Version = version.VersionId
            };
        }

        return version;
    }

    /// <summary>
    /// Stores a service's secret env vars as SecureStrings, in a revision of their own (see
    /// <see cref="EcsSecretRevisions"/>), and returns the revision its task definition must read; null when it has no
    /// secrets. With the ssm backend, each parameter's location and version is recorded in the state file.
    /// </summary>
    internal static async Task<int?> SyncSecretsAsync(
        EcsService svc, EnvironmentConfig config, EcsTargetConfig cfg, ISsmParameterClient client,
        IReadOnlySet<int>? inUse, CancellationToken ct)
    {
        if (svc.SecretEnv.Count == 0)
        {
            return null;
        }

        var secrets = svc.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
        var (revision, versions) = await EcsSecretRevisions.StageAsync(client, cfg, svc.Name, secrets, inUse, ct);
        if (config.Secrets.IsExternal)
        {
            foreach (var (key, version) in versions)
            {
                config.Secrets.References[$"{svc.Name}/{key}"] = new SecretReference
                {
                    Backend = SecretBackendType.Ssm,
                    Location = EcsSecretRevisions.ParameterName(cfg, svc.Name, revision, key),
                    Version = version.ToString(CultureInfo.InvariantCulture)
                };
            }
        }

        return revision;
    }

    /// <summary>
    /// The secret revisions the service's current deployments read, so staging a new one never deletes them. Null when
    /// they can't be read; then nothing is deleted.
    /// </summary>
    private async Task<IReadOnlySet<int>?> SecretRevisionsInUseAsync(EcsCliClient client, EcsTargetConfig cfg, string service, CancellationToken ct)
    {
        try
        {
            var status = await client.DescribeServiceAsync(service, ct);
            var taskDefinitions = status is null
                ? []
                : status.Deployments.Select(d => d.TaskDefinition).Append(status.TaskDefinition).OfType<string>().Distinct().ToList();
            var inUse = new HashSet<int>();
            foreach (var arn in taskDefinitions)
            {
                foreach (var source in await client.GetTaskDefinitionSecretSourcesAsync(arn, ct))
                {
                    if (EcsSecretRevisions.RevisionOf(cfg, service, source) is { } revision)
                    {
                        inUse.Add(revision);
                    }
                }
            }

            return inUse;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not read which secrets {Service} runs with ({Message}); old secret revisions are kept.", service, ex.Message);
            return null;
        }
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.AwsEcs;
    public string DisplayName => "AWS ECS (Fargate)";

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(
        EnvironmentConfig config, CancellationToken ct = default)
    {
        if (!await EcsCliClient.IsAvailableAsync(ct))
        {
            return (false, "AWS CLI ('aws') not found on PATH. Install it from https://aws.amazon.com/cli/");
        }

        var cfg = GetConfig(config);
        var client = ClientFor(cfg);
        return await client.PingAsync(ct);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var paths = new List<string>();
        foreach (var svc in services)
        {
            paths.Add(await _generator.WriteTaskDefinitionAsync(svc, config, cfg, outputDirectory, ct));
        }

        return paths;
    }

    // ── Validate ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var results = new List<ValidationResult>();
        var client = ClientFor(cfg);

        foreach (var svc in services)
        {
            var path = await _generator.WriteTaskDefinitionAsync(svc, config, cfg, outputDirectory, ct);
            var errors = await client.ValidateTaskDefinitionAsync(path, ct);
            results.Add(new ValidationResult { ArtifactName = path, Errors = errors });
        }

        return results;
    }

    // ── Plan ─────────────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);

        // Write task definitions to disk — apply reads these
        foreach (var svc in services)
        {
            await _generator.WriteTaskDefinitionAsync(svc, config, cfg, outputDirectory, ct);
        }

        var diff = await DiffServicesAsync(services, config, cfg, ct);
        return new PlanResult
        {
            ToCreate = [.. diff.Where(d => d.Kind == DiffKind.Added).Select(d => d.ServiceName)],
            ToUpdate = [.. diff.Where(d => d.Kind == DiffKind.Changed).Select(d => d.ServiceName)],
            ToDelete = [.. diff.Where(d => d.Kind == DiffKind.Removed).Select(d => d.ServiceName)],
            Unchanged = [.. diff.Where(d => d.Kind == DiffKind.Unchanged).Select(d => d.ServiceName)]
        };
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var client = ClientFor(cfg, services);
        var results = new List<DeploymentResult>();

        foreach (var svc in services)
        {
            var (result, _) = await ApplyOneAsync(svc, config, cfg, client, outputDirectory, cfg.WaitForStable, ct);
            results.Add(result);
        }

        return results;
    }

    /// <summary>Registers the task definition and creates or updates one service.</summary>
    private async Task<(DeploymentResult Result, string? TaskDefinitionArn)> ApplyOneAsync(
        EcsService svc, EnvironmentConfig config, EcsTargetConfig cfg, EcsCliClient client,
        string outputDirectory, bool waitForStable, CancellationToken ct)
    {
        var taskDefPath = Path.Combine(outputDirectory, $"{svc.Name}.taskdef.json");
        if (!File.Exists(taskDefPath))
        {
            return (new DeploymentResult
            {
                ServiceName = svc.Name,
                Success = false,
                Error = $"Task definition not found: {taskDefPath}. Run 'deployify plan' first."
            }, null);
        }

        string? taskDefArn = null;
        try
        {
            await client.EnsureClusterAsync(ct);
            taskDefArn = await RegisterTaskDefinitionAsync(svc, config, cfg, client, taskDefPath, ct);

            var serviceArn = await client.UpsertServiceAsync(
                svc.Name, taskDefArn, svc.DesiredCount, ct, setCountOnUpdate: svc.CountIsSet);

            if (waitForStable)
            {
                await client.WaitForStableAsync(svc.Name, ct);
                await EnsureRunsRevisionAsync(client, svc.Name, taskDefArn, ct);
            }

            // What diff compares with. A rollout that fails removes it again (see RestoreAsync).
            await client.TagSpecAsync(svc.Name, serviceArn, EcsTaskDefinitionGenerator.SpecHash(await File.ReadAllTextAsync(taskDefPath, ct)), ct);

            return (new DeploymentResult
            {
                ServiceName = svc.Name,
                DeploymentId = serviceArn,
                Success = true
            }, taskDefArn);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to deploy ECS service '{Name}'.", svc.Name);
            return (new DeploymentResult
            {
                ServiceName = svc.Name,
                Success = false,
                Error = ex.Message
            }, taskDefArn);
        }
    }

    /// <summary>
    /// After <c>services-stable</c>: throws unless the service settled on <paramref name="taskDefArn"/>. A service the
    /// circuit breaker rolled back (or that another deploy replaced) is stable too, on another revision.
    /// </summary>
    private static async Task EnsureRunsRevisionAsync(EcsCliClient client, string service, string taskDefArn, CancellationToken ct)
    {
        var status = await client.DescribeServiceAsync(service, ct);
        var primary = status?.Deployments.FirstOrDefault(d => d.Status == "PRIMARY");
        var running = primary?.TaskDefinition ?? status?.TaskDefinition;
        if (running is null || running == taskDefArn)
        {
            return;
        }

        var ours = status!.Deployments.FirstOrDefault(d => d.TaskDefinition == taskDefArn);
        var why = ours?.RolloutStateReason is { Length: > 0 } reason ? $": {reason}" : ".";
        throw new InvalidOperationException(
            $"ECS went back to {EcsRolloutHealth.Short(running)} instead of running {EcsRolloutHealth.Short(taskDefArn)}{why} " +
            "Check the new tasks' logs (deployify logs) for why they failed.");
    }

    /// <summary>
    /// Writes the service's secrets to their backend, then registers the task definition at
    /// <paramref name="taskDefPath"/> and returns its ARN. With Secrets Manager the file only
    /// names the secret, so a copy pinned to its full ARN and version is registered instead.
    /// </summary>
    private async Task<string> RegisterTaskDefinitionAsync(
        EcsService svc, EnvironmentConfig config, EcsTargetConfig cfg, EcsCliClient client, string taskDefPath, CancellationToken ct)
    {
        string? pinnedPath = null;
        try
        {
            var registerPath = taskDefPath;
            var original = await File.ReadAllTextAsync(taskDefPath, ct);
            var json = original;
            if (UsesSecretsManager(config))
            {
                if (await SyncSecretsManagerAsync(svc, config, cfg, client, ct) is { } version)
                {
                    json = EcsTaskDefinitionGenerator.PinSecretsManagerReferences(json, version.Arn, version.VersionId);
                }
            }
            else if (await SyncSecretsAsync(svc, config, cfg, client, await SecretRevisionsInUseAsync(client, cfg, svc.Name, ct), ct) is { } revision)
            {
                // The file names the secrets' revision with a placeholder: register a copy that names this one.
                json = EcsSecretRevisions.Fill(json, revision);
            }

            // Without executionRoleArn the file has none: fill in the account's ecsTaskExecutionRole.
            if (!EcsTaskDefinitionGenerator.HasExecutionRole(json))
            {
                json = EcsTaskDefinitionGenerator.WithExecutionRole(json, await client.ResolveExecutionRoleArnAsync(ct));
            }

            if (!ReferenceEquals(json, original))
            {
                pinnedPath = Path.Combine(Path.GetTempPath(), $"deployify-taskdef-{svc.Name}-{Guid.NewGuid():N}.json");
                await File.WriteAllTextAsync(pinnedPath, json, new System.Text.UTF8Encoding(false), ct);
                registerPath = pinnedPath;
            }

            var arn = await client.RegisterTaskDefinitionAsync(registerPath, ct);
            logger.LogInformation("Registered task definition: {Arn}", arn);
            return arn;
        }
        finally
        {
            if (pinnedPath is not null)
            {
                File.Delete(pinnedPath);
            }
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = ClientFor(cfg);
        var status = await client.DescribeServiceAsync(service, ct);
        if (status is null || status.Status == "INACTIVE" || status.TaskDefinition is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var data = new Dictionary<string, string>
        {
            [DesiredCountKey] = status.DesiredCount.ToString(CultureInfo.InvariantCulture)
        };
        // Each task definition revision reads its own secrets (a pinned Secrets Manager version, or an SSM revision that
        // is never overwritten), so going back to the previous revision brings its secrets back too.
        return new ServiceSnapshot
        {
            ServiceName = service,
            Existed = true,
            Revision = status.TaskDefinition,
            Data = data
        };
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var svc = services.FirstOrDefault(s => s.Name == service);
        if (svc is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "not an ECS service in this manifest" };
        }

        // The rollout engine does its own health gate, so don't block on services-stable here.
        var (result, taskDefArn) = await ApplyOneAsync(
            svc, config, cfg, ClientFor(cfg, services), outputDirectory, waitForStable: false, ct);
        return new AppliedRevision
        {
            ServiceName = service,
            Success = result.Success,
            Revision = taskDefArn,
            Error = result.Error
        };
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var status = await ClientFor(cfg).DescribeServiceAsync(service, ct);
        // The circuit breaker goes with every strategy (see EcsCliClient), so ECS rolls back by itself exactly when it's on.
        return EcsRolloutHealth.Evaluate(status, revision, cfg.DeploymentCircuitBreaker);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = ClientFor(cfg);

        if (snapshot is { Existed: true, Revision: { } previous })
        {
            // Secrets first: the restored tasks read their SSM parameters when they start.
            await RestoreSsmVersionsAsync(client, snapshot, ct);

            var count = snapshot.Data.TryGetValue(DesiredCountKey, out var raw) &&
                        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                ? n
                : cfg.DefaultDesiredCount;
            await client.RestoreServiceAsync(snapshot.ServiceName, previous, count, ct);
            // The service no longer runs what its deployify-spec tag says: diff shows it as changed until the next deploy.
            await client.UntagSpecAsync(snapshot.ServiceName, ct);
            logger.LogInformation("Rolled {Name} back to {Arn}.", snapshot.ServiceName, previous);
            return previous; // task definitions are immutable: wait for this very one
        }

        // A service this rollout created has nothing to go back to: stop its tasks.
        if (await client.DescribeServiceAsync(snapshot.ServiceName, ct) is { Status: not "INACTIVE" })
        {
            await client.ScaleServiceAsync(snapshot.ServiceName, 0, ct);
            logger.LogInformation("Scaled new service {Name} to zero.", snapshot.ServiceName);
        }

        return null;
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(GetConfig(config).DeploymentCircuitBreaker);

    // ── Canary and blue-green: ECS's own deployment strategies ────────────────

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Native;

    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var svc = (await _generator.GenerateAsync(manifest, config, cfg, ct)).FirstOrDefault(s => s.Name == service);
        var serviceConnect = cfg.ServiceConnectNamespace is not null && svc is { PortMappings.Count: > 0 };
        return EcsStrategies.UnsupportedReason(strategy, serviceConnect);
    }

    private const string DesiredCountKey = "desiredCount";
    private const string SsmVersionsKey = "ssmVersions";

    /// <summary>
    /// Snapshots from earlier versions, which overwrote SSM parameters in place, recorded each parameter's version:
    /// writes each one's captured version back as its newest version. SSM keeps the last 100 versions of a parameter,
    /// so this works from a later process too. New snapshots don't record them (see <see cref="EcsSecretRevisions"/>).
    /// </summary>
    private async Task RestoreSsmVersionsAsync(EcsCliClient client, ServiceSnapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Data.TryGetValue(SsmVersionsKey, out var raw))
        {
            return;
        }

        var versions = JsonSerializer.Deserialize<Dictionary<string, long>>(raw) ?? new Dictionary<string, long>();
        foreach (var (name, version) in versions)
        {
            var current = await client.GetParameterAsync(name, ct);
            if (current?.Version == version)
            {
                continue;
            }

            var old = await client.GetParameterAsync($"{name}:{version.ToString(CultureInfo.InvariantCulture)}", ct)
                      ?? throw new InvalidOperationException($"SSM parameter {name} no longer has version {version}.");
            await client.PutSecureStringParameterAsync(name, old.Value.Reveal(), ct);
            logger.LogInformation("Restored SSM parameter {Name} to version {Version}'s value.", name, version);
        }
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    public async Task PublishAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string appHostDirectory,
        CancellationToken ct = default)
        => await publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    // ── Explain ───────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);

        return [
            .. services.Select(svc => new ServiceExplanation
            {
                Name = svc.Name,
                Image = svc.Image,
                ImageTag = svc.ImageTag,
                Count = svc.DesiredCount,
                Env = ResolvedEnvironment.ForDisplay(svc.Env, svc.SecretEnv),
                Ports = [.. svc.PortMappings.Select(p => $"{p.ContainerPort}/{p.Protocol}")],
                Dependencies = svc.Dependencies,
                AdditionalInfo = new Dictionary<string, string>
                {
                    ["cluster"] = cfg.ClusterName,
                    ["region"] = cfg.Region,
                    ["launchType"] = cfg.LaunchType.ToString(),
                    ["cpu"] = $"{svc.Cpu} units",
                    ["memory"] = $"{svc.Memory} MiB",
                    ["type"] = svc.IsProjectService ? "project" : "container",
                    ["healthCheck"] = svc.HealthCheck?.ToString() ?? "none"
                }
            })
        ];
    }

    // ── Graph ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return 
        [
            .. (await _generator.GenerateAsync(manifest, config, cfg, ct))
                .SelectMany(svc => svc.Dependencies.Select(dep =>
                    new ServiceDependency { From = dep, To = svc.Name }))
        ];
    }

    // ── Diff ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return await DiffServicesAsync(await _generator.GenerateAsync(manifest, config, cfg, ct), config, cfg, ct);
    }

    /// <summary>
    /// Each service against what runs: added when ECS has no such service, changed when it runs another task
    /// definition family or was deployed from another task definition file (its <c>deployify-spec</c> tag), and removed
    /// for Deployify's services of this environment the app no longer has.
    /// </summary>
    private async Task<IReadOnlyList<DiffEntry>> DiffServicesAsync(
        IReadOnlyList<EcsService> services, EnvironmentConfig config, EcsTargetConfig cfg, CancellationToken ct)
    {
        var client = ClientFor(cfg);
        IReadOnlyDictionary<string, EcsDescribedService> running;
        try
        {
            running = await client.DescribeServicesAsync(services.Select(s => s.Name), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not describe the ECS services ({Message}); every service is shown as new.", ex.Message);
            return [.. services.Select(s => new DiffEntry { ServiceName = s.Name, Kind = DiffKind.Added })];
        }

        var entries = new List<DiffEntry>();
        foreach (var svc in services)
        {
            if (!running.TryGetValue(svc.Name, out var live))
            {
                entries.Add(new DiffEntry { ServiceName = svc.Name, Kind = DiffKind.Added });
                continue;
            }

            // The hash covers the whole file: image, environment, secret names, ports, CPU, memory, roles and family.
            var spec = EcsTaskDefinitionGenerator.SpecHash(EcsTaskDefinitionGenerator.SerializeTaskDefinition(svc, config, cfg));
            var liveSpec = live.Tags.GetValueOrDefault(EcsOwnership.SpecTag);
            entries.Add(liveSpec == spec
                ? new DiffEntry { ServiceName = svc.Name, Kind = DiffKind.Unchanged }
                : new DiffEntry
                {
                    ServiceName = svc.Name,
                    Kind = DiffKind.Changed,
                    Field = "taskDefinition",
                    OldValue = liveSpec ?? "(not deployed from this version's task definition file)",
                    NewValue = spec
                });
        }

        // Only services Deployify tagged (for this environment) are candidates for deletion.
        var desired = services.Select(s => s.Name).ToHashSet();
        foreach (var name in (await RemovableAsync(client, cfg, ct)).Except(desired))
        {
            entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Removed });
        }

        return entries;
    }

    /// <summary>
    /// Services plan may list for deletion: tagged as Deployify's and not tagged for another
    /// environment. Empty when ECS can't be asked, so an outage never shows up as deletions.
    /// </summary>
    private async Task<IReadOnlyList<string>> RemovableAsync(EcsCliClient client, EcsTargetConfig cfg, CancellationToken ct)
    {
        try
        {
            return
            [
                .. Owned(await client.GetManagedServicesAsync(ct), cfg)
                    .Where(m => m.Environment is null || cfg.DeployifyEnvironment is null || m.Environment == cfg.DeployifyEnvironment)
                    .Select(m => m.Name)
            ];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Could not list Deployify's ECS services: {Message}", ex.Message);
            return [];
        }
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return [.. Owned(await ClientFor(cfg).GetManagedServicesAsync(ct), cfg).Select(m => new ManagedService(m.Name, m.Arn, m.Environment))];
    }

    /// <summary>
    /// Leaves out services tagged as Deployify's but with no environment tag, when this environment has a name: they
    /// were deployed before environments were tagged, possibly by another environment on the same cluster, so neither
    /// prune nor destroy may take them. Their next deploy tags them; until then they get a warning.
    /// </summary>
    private IEnumerable<EcsManagedService> Owned(IReadOnlyList<EcsManagedService> managed, EcsTargetConfig cfg)
    {
        if (cfg.DeployifyEnvironment is null)
        {
            return managed;
        }

        var untagged = managed.Where(m => m.Environment is null).Select(m => m.Name).ToList();
        if (untagged.Count > 0)
        {
            logger.LogWarning(
                "ECS services {Services} carry no {Tag} tag, so it isn't known which environment they belong to: prune and destroy " +
                "leave them alone. Deploying them from their environment tags them.", string.Join(", ", untagged), EcsOwnership.EnvironmentTag);
        }

        return managed.Where(m => m.Environment is not null);
    }

    /// <summary>
    /// Deletes the service, deregisters its task definition revisions, and (unless secrets are
    /// kept) deletes its SSM parameters under <c>{secretsPrefix}/{service}</c> and, with the
    /// SecretsManager backend, schedules its secret for deletion.
    /// </summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = ClientFor(cfg);
        await client.DeleteServiceAsync(service, ct);
        var family = EcsTaskDefinitionGenerator.Family(cfg, service);
        var revisions = await client.DeregisterTaskDefinitionsAsync(family, ct);
        logger.LogInformation(
            "Deleted ECS service {Service} and deregistered {Count} revision(s) of task definition family {Family}.",
            service, revisions, family);
        // Before families were named per environment, a service's family was its bare name, shared by every
        // environment in the account. Those revisions may still be another environment's, so they're left alone.
        if (!options.KeepSecrets)
        {
            var path = $"{EcsTaskDefinitionGenerator.SecretsPrefix(cfg)}/{service}";
            var count = await client.DeleteParametersByPathAsync(path, ct);
            if (count > 0)
            {
                logger.LogInformation("Deleted {Count} SSM parameter(s) under {Path}.", count, path);
            }

            if (UsesSecretsManager(config))
            {
                var name = EcsTaskDefinitionGenerator.ServiceSecretName(cfg, service);
                if (await client.DeleteSecretAsync(name, ct))
                {
                    logger.LogInformation(
                        "Scheduled secret {Name} for deletion in {Days} days; deploying {Service} again before then restores it.",
                        name, EcsCliClient.SecretRecoveryWindowDays, service);
                }
            }
        }
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kept = new List<string>
        {
            $"the cluster '{cfg.ClusterName}', its networking, load balancers and log groups",
            UsesSecretsManager(config)
                ? $"generated parameter values in the secret {EcsTaskDefinitionGenerator.GeneratedParametersSecretName(cfg)}"
                : $"generated parameter values under {EcsTaskDefinitionGenerator.GeneratedParametersPath(cfg)}",
            "images in the registry"
        };
        if (options.KeepSecrets)
        {
            kept.Add(UsesSecretsManager(config)
                ? $"the services' secrets under {EcsTaskDefinitionGenerator.ServiceSecretName(cfg, "*")} (--keep-secrets)"
                : $"the services' SSM parameters under {EcsTaskDefinitionGenerator.SecretsPrefix(cfg)} (--keep-secrets)");
        }

        return Task.FromResult<IReadOnlyList<string>>(kept);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static EcsTargetConfig GetConfig(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue("ecs", out var raw) && raw is JsonElement el
            ? el.Deserialize<EcsTargetConfig>(TargetConfigJsonOptions.Default) ?? new EcsTargetConfig()
            : new EcsTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        return cfg;
    }
}
