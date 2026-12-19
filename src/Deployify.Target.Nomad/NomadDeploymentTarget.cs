using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.ResourceSources;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// IDeploymentTarget implementation for HashiCorp Nomad.
/// Config is read from environmentConfig.TargetConfig["nomad"].
/// </summary>
public sealed class NomadDeploymentTarget(
    JobGenerator jobGenerator,
    IPublisher publisher,
    ILogger<NomadDeploymentTarget> logger,
    ILoggerFactory loggerFactory) : IDeploymentTarget, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IResourceSourceProvider,
        IServiceLogSource, IJobTarget
{
    private readonly NomadRollout _rollout = new(logger);

    /// <summary>Waits between looks at a running job. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    /// <summary>The time a run is named after. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>A batch job registered under the job's name; see <see cref="NomadJobRuns"/>.</summary>
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var job = (await jobGenerator.GenerateAsync(request.Manifest, request.Config, ct)).FirstOrDefault(j => j.Name == request.Job);
        if (job is null)
        {
            return JobRunResult.Failed("not a Nomad job in this manifest");
        }

        var path = await jobGenerator.WriteJobAsync(job, request.Config, Path.Combine(request.OutputDirectory, "jobs"), ct);
        var cfg = GetConfig(request.Config);
        using var client = BuildClient(cfg);
        try
        {
            await EnsureVolumesAsync(client, cfg, job.Volumes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message, job.Name);
        }

        return await NomadJobRuns.RunAsync(client, path, job.Name,
            job.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString()), request, Clock(), JobPollDelay, ct);
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.Nomad;
    public string DisplayName => "HashiCorp Nomad";

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        var ok = await client.PingAsync(ct);
        return ok ? (true, null) : (false, $"Cannot reach Nomad at {cfg.EffectiveAddress}. Is it running?");
    }

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        var paths = new List<string>();
        foreach (var job in jobs)
        {
            paths.Add(await jobGenerator.WriteJobAsync(job, config, outputDirectory, ct));
        }

        return paths;
    }

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        var results = new List<ValidationResult>();
        using var client = BuildClient(cfg);
        foreach (var job in jobs)
        {
            var jobPath = await jobGenerator.WriteJobAsync(job, config, outputDirectory, ct);
            var errors = await client.ValidateJobAsync(jobPath, ct);
            results.Add(new ValidationResult { ArtifactName = jobPath, Errors = errors });
        }

        return results;
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return PlanResult.FromDiff(await CompareWithClusterAsync(manifest, config, cfg, outputDirectory, ct));
    }

    /// <summary>
    /// Writes every job file (apply reads these) and asks Nomad what submitting each would
    /// change; plan and diff both use this, so they agree. A job that isn't running is Added;
    /// one Nomad's plan API reports no change for is Unchanged, otherwise Changed. When the
    /// plan call itself fails the job is Unknown, with the reason, rather than guessed. An
    /// unreachable Nomad is treated as empty, with a warning.
    /// </summary>
    private async Task<List<DiffEntry>> CompareWithClusterAsync(
        AspireManifest manifest, EnvironmentConfig config, NomadTargetConfig cfg, string outputDirectory, CancellationToken ct)
    {
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        var paths = new Dictionary<string, string>();
        foreach (var job in jobs)
        {
            paths[job.Name] = await jobGenerator.WriteJobAsync(job, config, outputDirectory, ct);
        }

        using var client = BuildClient(cfg);
        HashSet<string> running, managed;
        IReadOnlySet<string> foreign;
        try
        {
            running = [.. await client.GetRunningJobNamesAsync(ct: ct)];
            managed = [.. await client.GetRunningJobNamesAsync(managedOnly: true, ct)];
            foreign = await client.GetForeignJobNamesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without Nomad nothing can be compared: every service is unknown, not new, so the plan
            // doesn't look like a first deploy, and no job is proposed for removal.
            logger.LogDebug("Could not reach Nomad at {Address}: {Message}", cfg.EffectiveAddress, ex.Message);
            var reason = $"could not reach Nomad at {cfg.EffectiveAddress}: {ex.Message}";
            return [.. jobs.Select(j => new DiffEntry { ServiceName = j.Name, Kind = DiffKind.Unknown, Reason = reason })];
        }

        var entries = new List<DiffEntry>();
        foreach (var job in jobs)
        {
            // Another team's job of the same name: apply refuses to replace it.
            if (foreign.Contains(job.Name))
            {
                entries.Add(new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unknown, Reason = NomadClient.ForeignJobMessage(job.Name) });
                continue;
            }

            if (!running.Contains(job.Name))
            {
                entries.Add(new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Added });
                continue;
            }

            var (diffType, error) = await TryPlanAsync(client, job.Name, paths[job.Name], SecretValues(job), ct);
            entries.Add(diffType switch
            {
                null => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unknown, Reason = error },
                "None" => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unchanged },
                _ => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Changed, Field = "job spec" }
            });
        }

        // Only jobs Deployify created are candidates for deletion.
        foreach (var name in managed.Except(jobs.Select(j => j.Name)))
        {
            entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Removed });
        }

        return entries;
    }

    /// <summary>
    /// Nomad's diff type ("None", "Added", "Edited"…), or null and the reason when the plan call fails.
    /// A job whose secrets changed is planned with the new revision of them, so it shows as changed.
    /// </summary>
    private async Task<(string? DiffType, string? Error)> TryPlanAsync(
        NomadClient client, string jobName, string jobPath, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
    {
        try
        {
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.PeekAsync(client, jobName, secrets, ct) : null;
            return (await client.PlanJobAsync(jobPath, revision, ct), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not plan {Path}: {Message}", Path.GetFileName(jobPath), ex.Message);
            return (null, $"Nomad could not plan the job: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        var results = new List<DeploymentResult>();
        using var client = BuildClient(cfg);

        foreach (var job in jobs)
        {
            results.Add(await ApplyOneAsync(client, cfg, job, outputDirectory, ct));
        }

        return results;
    }

    /// <summary>
    /// Creates the job's missing host volumes, stages its secrets as a new revision next to the ones
    /// running allocations read, and submits the job file that plan wrote, naming that revision.
    /// </summary>
    private async Task<DeploymentResult> ApplyOneAsync(
        NomadClient client, NomadTargetConfig cfg, NomadJob job, string outputDirectory, CancellationToken ct)
    {
        // Read the file plan already wrote — do not regenerate
        var jobPath = Path.Combine(outputDirectory, NomadJobFile.FileName(job.Name));
        if (!File.Exists(jobPath))
        {
            return new DeploymentResult
            {
                ServiceName = job.Name, Success = false,
                Error = $"Artifact not found: {jobPath}. Run 'deployify plan' first."
            };
        }

        try
        {
            // Volumes first: Nomad can only place the job on the node that has them.
            await EnsureVolumesAsync(client, cfg, job.Volumes, ct);

            // Secrets first: the new job version's template reads them when its tasks start. The
            // running version keeps reading its own revision, so it doesn't restart.
            var secrets = SecretValues(job);
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.StageAsync(client, job.Name, secrets, ct) : null;
            var evalId = await client.SubmitJobAsync(jobPath, revision, ct);
            return new DeploymentResult { ServiceName = job.Name, DeploymentId = evalId, Success = true };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to submit job '{Name}'.", job.Name);
            return new DeploymentResult { ServiceName = job.Name, Success = false, Error = ex.Message };
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        return await _rollout.CaptureAsync(client, cfg.Namespace, service, ct);
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var job = (await jobGenerator.GenerateAsync(manifest, config, ct)).FirstOrDefault(j => j.Name == service);
        if (job is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "not a Nomad job in this manifest" };
        }

        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        var result = await ApplyOneAsync(client, cfg, job, outputDirectory, ct);
        if (!result.Success)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = result.Error };
        }

        return new AppliedRevision
        {
            ServiceName = service,
            Success = true,
            Revision = await NomadRollout.CurrentVersionAsync(client, service, ct)
        };
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        return await _rollout.ObserveAsync(client, cfg.Namespace, service, revision, cfg.AutoRevert, ct);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        return await _rollout.RestoreAsync(client, cfg.Namespace, snapshot, ct);
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(GetConfig(config).AutoRevert);

    // ── Canary and blue-green: Nomad's own canaries, promoted by Deployify ────

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    /// <summary>The canary count is in the job's update block, so the share is fixed for the whole rollout.</summary>
    public TrafficPrecision Precision => TrafficPrecision.Fixed;

    /// <summary>
    /// No canary or blue-green for a service with a volume (the new version would share its data) or
    /// on fixed host ports (the new version couldn't run on the same node as the old one).
    /// </summary>
    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
    {
        if ((await jobGenerator.GenerateAsync(manifest, config, ct)).FirstOrDefault(j => j.Name == service) is not { } job)
        {
            return null;
        }

        return NomadVolumes.StrategyUnsupportedReason(job.Volumes)
               ?? (job.Ports.Count > 0 && !job.DynamicPorts
                   ? $"it takes fixed host ports ({string.Join(", ", job.Ports.Select(p => p.Static))}), so its new version " +
                     "can't run on the same node as the old one (a service with a Dapr sidecar, fixedPorts, registerServices: false or raw_exec)"
                   : null);
    }

    /// <summary>Submits the job, whose update block asks for canaries; Nomad starts them next to the running allocations.</summary>
    public Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
        => ApplyServiceAsync(manifest, config, outputDirectory, service, ct);

    public async Task<HealthObservation> ObserveCandidateAsync(
        EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(GetConfig(config));
        return await NomadRollout.ObserveCanariesAsync(client, service, candidate, cfg.AutoRevert, ct);
    }

    /// <summary>Changes nothing: Nomad's canary count is fixed. Returns the canaries' share of the allocations.</summary>
    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        return await NomadRollout.CanaryShareAsync(client, service, candidate, ct);
    }

    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        await _rollout.PromoteAsync(client, service, candidate, ct);
        return candidate;
    }

    /// <summary>Nothing to clean up: Nomad stops the old allocations itself once the canaries are promoted.</summary>
    public Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => Task.CompletedTask;

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>The job's main task in each running allocation, read through the client filesystem API.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        await foreach (var line in NomadLogs.ReadAsync(client, query.Service, query, ct))
        {
            yield return line;
        }
    }

    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        return await NomadLifecycle.ListManagedAsync(client, ct);
    }

    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        await NomadLifecycle.DeleteServiceAsync(client, service, options, logger, ct);
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(NomadLifecycle.DescribeKept(GetConfig(config).Namespace, options));

    public async Task PublishAsync(
        AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => await publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        return 
        [
            .. jobs.Select(j => new ServiceExplanation
            {
                Name = j.Name,
                Image = j.Image,
                ImageTag = j.ImageTag ?? config.ImageTag,
                Count = j.Count,
                Env = ResolvedEnvironment.ForDisplay(j.Env.Concat(j.DiscoveredEnv).ToDictionary(), j.SecretEnv)
                    .ToDictionary(kv => kv.Key, kv => ServiceDiscovery.ForDisplay(kv.Value)),
                Ports = [.. j.Ports.Select(p => p.To.HasValue ? $"{p.Label}:{p.To}" : p.Label)],
                Dependencies = j.Dependencies,
                AdditionalInfo = new Dictionary<string, string> { ["namespace"] = cfg.Namespace, ["datacenters"] = string.Join(", ", cfg.Datacenters), ["mode"] = cfg.DeploymentMode.ToString(), ["volumes"] = Describe(j.Volumes) }
            })
        ];
    }

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => 
        [
            .. (await jobGenerator.GenerateAsync(manifest, config, ct))
                .SelectMany(j => j.Dependencies.Select(dep => new ServiceDependency { From = dep, To = j.Name }))
        ];

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
        => await CompareWithClusterAsync(manifest, config, GetConfig(config), outputDirectory, ct);

    /// <summary>The environment's jobs and allocations, for <c>deployify dashboard</c>.</summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    {
        var cfg = GetConfig(config);
        return new NomadResourceSource(BuildClient(cfg), cfg, options, loggers.CreateLogger<NomadResourceSource>());
    }

    /// <summary>Creates the host volumes Nomad doesn't have yet, unless they come from the clients' configuration.</summary>
    private Task EnsureVolumesAsync(NomadClient client, NomadTargetConfig cfg, IReadOnlyList<NomadVolume> volumes, CancellationToken ct)
        => cfg.CreateVolumes ? NomadVolumes.EnsureAsync(client, volumes, cfg.Datacenters, logger, ct, JobPollDelay) : Task.CompletedTask;

    /// <summary>For explain: each volume and where it is mounted.</summary>
    private static string Describe(IReadOnlyList<NomadVolume> volumes)
        => volumes.Count == 0 ? "none" : string.Join(", ", volumes.Select(v => $"{v.Source}→{v.Target}{(v.ReadOnly ? " (read-only)" : "")}"));

    /// <summary>The job's secret env vars with their values, for its Nomad Variable.</summary>
    private static Dictionary<string, string> SecretValues(NomadJob job)
        => job.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);

    private static NomadTargetConfig GetConfig(EnvironmentConfig config)
    {
        if (config.TargetConfig.TryGetValue("nomad", out var raw) && raw is JsonElement el)
        {
            var cfg = el.Deserialize<NomadTargetConfig>(TargetConfigJsonOptions.Default) ?? new NomadTargetConfig();
            cfg.StateDirectory = config.StateDirectory;
            return cfg;
        }

        return new NomadTargetConfig { StateDirectory = config.StateDirectory };
    }

    private NomadClient BuildClient(NomadTargetConfig cfg)
    {
        var region = ApiConnection.NomadRegion(cfg.Region);
        var tls = ApiConnection.NomadTls(
            cfg.CaCert, cfg.CaPath, cfg.ClientCert, cfg.ClientKey, cfg.TlsServerName, cfg.TlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveAddress, Secrets.Resolve(cfg.Token, "NOMAD_TOKEN"),
            loggerFactory.CreateLogger<NomadClient>(), cfg.Namespace,
            Secrets.Resolve(cfg.RegistryPassword, "DEPLOYIFY_REGISTRY_PASSWORD"), ApiConnection.Handler(tls, region), region);
    }
}
