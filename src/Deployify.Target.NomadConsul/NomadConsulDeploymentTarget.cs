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
using Deployify.Target.Nomad;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Deployment target for Nomad jobs that use Consul Connect service mesh.
///
/// Each Aspire service is rendered as a Nomad job with:
///   - <c>network { mode = "bridge" }</c>
///   - A <c>service { connect { sidecar_service { upstreams { ... } } } }</c> block
///     that registers the service in the Consul catalog and wires upstream
///     dependencies through the Envoy sidecar proxy
///   - Upstream loopback ports injected as env vars so applications can
///     discover peers at <c>localhost:&lt;port&gt;</c>
///
/// Plan pings both Nomad and Consul to check connectivity.
/// Apply submits jobs to Nomad; Consul registration happens automatically
/// through Nomad's built-in Consul integration.
/// </summary>
public sealed class NomadConsulDeploymentTarget(
    IPublisher publisher,
    ILogger<NomadConsulDeploymentTarget> logger,
    ILoggerFactory loggerFactory) : IDeploymentTarget, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IServiceLogSource, IJobTarget
{
    private readonly NomadRollout _rollout = new(logger);

    /// <summary>Waits between looks at a running job. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    /// <summary>The time a run is named after. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// A batch job registered under the job's name, with its Consul Connect sidecar, so it reaches
    /// its upstreams like a service; see <see cref="NomadJobRuns"/>.
    /// </summary>
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var cfg = GetConfig(request.Config);
        var job = (await Generator.GenerateAsync(request.Manifest, request.Config, cfg, ct)).FirstOrDefault(j => j.Name == request.Job);
        if (job is null)
        {
            return JobRunResult.Failed("not a Nomad job in this manifest");
        }

        var path = await Generator.WriteJobAsync(job, request.Config, cfg, Path.Combine(request.OutputDirectory, "jobs"), ct);
        using var client = BuildNomadClient(cfg);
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

    private readonly Lazy<ConsulJobGenerator> _generator = new(
        () => new ConsulJobGenerator(loggerFactory.CreateLogger<ConsulJobGenerator>()));

    private ConsulJobGenerator Generator => _generator.Value;

    public DeploymentTargetType TargetType => DeploymentTargetType.NomadConsul;
    public string DisplayName => "HashiCorp Nomad + Consul Connect";

    // ── Logs ─────────────────────────────────────────────────────────────────

    /// <summary>The job's main task in each running allocation, as on the Nomad target.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var client = BuildNomadClient(GetConfig(config));
        await foreach (var line in NomadLogs.ReadAsync(client, query.Service, query, ct))
        {
            yield return line;
        }
    }

    // ── Ping ─────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(
        EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);

        // Check Nomad
        using var nomadClient = BuildNomadClient(cfg);
        if (!await nomadClient.PingAsync(ct))
        {
            return (false, $"Cannot reach Nomad at {cfg.EffectiveNomadAddress}.");
        }

        // Check Consul
        using var consulClient = BuildConsulClient(cfg);
        if (!await consulClient.PingAsync(ct))
        {
            return (false, $"Cannot reach Consul at {cfg.EffectiveConsulAddress}.");
        }

        return (true, null);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await Generator.GenerateAsync(manifest, config, cfg, ct);
        var paths = new List<string>();
        foreach (var job in jobs)
        {
            paths.Add(await Generator.WriteJobAsync(job, config, cfg, outputDirectory, ct));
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
        var jobs = await Generator.GenerateAsync(manifest, config, cfg, ct);
        var paths = new List<string>();
        foreach (var job in jobs)
        {
            paths.Add(await Generator.WriteJobAsync(job, config, cfg, outputDirectory, ct));
        }

        // An unreachable Nomad used to count as valid; now every job says it couldn't be checked.
        using var nomadClient = BuildNomadClient(cfg);
        return await NomadValidation.ValidateAsync(nomadClient, cfg.EffectiveNomadAddress, paths, ct);
    }

    // ── Plan ─────────────────────────────────────────────────────────────────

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
        AspireManifest manifest, EnvironmentConfig config, NomadConsulTargetConfig cfg, string outputDirectory, CancellationToken ct)
    {
        var jobs = await Generator.GenerateAsync(manifest, config, cfg, ct);
        var paths = new Dictionary<string, string>();
        foreach (var job in jobs)
        {
            paths[job.Name] = await Generator.WriteJobAsync(job, config, cfg, outputDirectory, ct);
        }

        using var client = BuildNomadClient(cfg);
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
            logger.LogDebug("Could not reach Nomad at {Address}: {Message}", cfg.EffectiveNomadAddress, ex.Message);
            var reason = $"could not reach Nomad at {cfg.EffectiveNomadAddress}: {ex.Message}";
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

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await Generator.GenerateAsync(manifest, config, cfg, ct);
        var results = new List<DeploymentResult>();
        using var nomadClient = BuildNomadClient(cfg);

        foreach (var job in jobs)
        {
            results.Add(await ApplyOneAsync(nomadClient, cfg, job, outputDirectory, ct));
        }

        return results;
    }

    private async Task<DeploymentResult> ApplyOneAsync(
        NomadClient nomadClient, NomadConsulTargetConfig cfg, ConsulJob job, string outputDirectory, CancellationToken ct)
    {
        var jobPath = Path.Combine(outputDirectory, NomadJobFile.FileName(job.Name));
        if (!File.Exists(jobPath))
        {
            return new DeploymentResult
            {
                ServiceName = job.Name,
                Success = false,
                Error = $"Artifact not found: {jobPath}. Run 'deployify plan' first."
            };
        }

        try
        {
            // Volumes first: Nomad can only place the job on the node that has them.
            await EnsureVolumesAsync(nomadClient, cfg, job.Volumes, ct);

            // Secrets first: the new job version's template reads them when its tasks start. The
            // running version keeps reading its own revision, so it doesn't restart.
            var secrets = SecretValues(job);
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.StageAsync(nomadClient, job.Name, secrets, ct) : null;
            var evalId = await nomadClient.SubmitJobAsync(jobPath, revision, ct);
            logger.LogInformation(
                "Submitted Consul Connect job '{Name}', evalId={EvalId}", job.Name, evalId);
            return new DeploymentResult
            {
                ServiceName = job.Name,
                DeploymentId = evalId,
                Success = true
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to submit job '{Name}'.", job.Name);
            return new DeploymentResult
            {
                ServiceName = job.Name,
                Success = false,
                Error = ex.Message
            };
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildNomadClient(cfg);
        return await _rollout.CaptureAsync(client, cfg.NomadNamespace, service, ct);
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var job = (await Generator.GenerateAsync(manifest, config, cfg, ct)).FirstOrDefault(j => j.Name == service);
        if (job is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "not a Nomad job in this manifest" };
        }

        using var client = BuildNomadClient(cfg);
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

    /// <summary>
    /// Nomad's deployment status first; once Nomad calls the version healthy, a service that
    /// registers a Consul check must also pass it in Consul on every allocation of that version.
    /// </summary>
    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildNomadClient(cfg);
        var nomad = await _rollout.ObserveAsync(client, cfg.NomadNamespace, service, revision, cfg.AutoRevert, ct);
        return await GateOnConsulAsync(cfg, client, service, revision, nomad, ct);
    }

    /// <summary>
    /// Holds a version Nomad calls healthy until every one of its running allocations passes the
    /// service's Consul check. Whether the service registers a check is read from the job itself,
    /// so the gate holds in any process, a later rollback included. When Consul turns the token
    /// down the version fails, with the reason; when Consul can't be reached the gate keeps waiting
    /// and says why.
    /// </summary>
    private async Task<HealthObservation> GateOnConsulAsync(
        NomadConsulTargetConfig cfg, NomadClient client, string service, string revision, HealthObservation nomad,
        CancellationToken ct)
    {
        if (nomad.State != HealthState.Healthy ||
            await client.GetJobJsonAsync(service, ct) is not { } jobJson ||
            !ConsulHealthGate.RegistersCheck(jobJson, service))
        {
            return nomad;
        }

        var allocations = ConsulHealthGate.RunningAllocations(
            await client.GetJobAllocationsJsonAsync(service, ct), NomadRollout.ParseVersion(revision));
        if (allocations.Count == 0)
        {
            return nomad;
        }

        IReadOnlyList<ConsulInstance> instances;
        try
        {
            using var consul = BuildConsulClient(cfg);
            instances = await consul.GetServiceInstancesAsync(service, cfg.ConsulNamespace, cfg.ConsulDatacenter, ct);
        }
        catch (System.Net.Http.HttpRequestException ex)
            when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            return HealthObservation.Failed(
                $"Consul won't show the health of {service} ({ex.Message}); the Consul token needs service:read and node:read");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthObservation.Progressing($"{nomad.Detail}; can't read {service}'s health from Consul: {ex.Message}");
        }

        return ConsulHealthGate.Evaluate(nomad, allocations, instances, service);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildNomadClient(cfg);
        return await _rollout.RestoreAsync(client, cfg.NomadNamespace, snapshot, ct);
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(GetConfig(config).AutoRevert);

    // ── Canary and blue-green: Nomad's own canaries, promoted by Deployify ────

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    /// <summary>The canary count is in the job's update block, so the share is fixed for the whole rollout.</summary>
    public TrafficPrecision Precision => TrafficPrecision.Fixed;

    /// <summary>A service with a volume has no canary or blue-green: the new version would share its data.</summary>
    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
        => (await Generator.GenerateAsync(manifest, config, GetConfig(config), ct)).FirstOrDefault(j => j.Name == service) is { } job
            ? NomadVolumes.StrategyUnsupportedReason(job.Volumes)
            : null;

    /// <summary>Submits the job, whose update block asks for canaries; Nomad starts them next to the running allocations.</summary>
    public Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
        => ApplyServiceAsync(manifest, config, outputDirectory, service, ct);

    public async Task<HealthObservation> ObserveCandidateAsync(
        EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildNomadClient(cfg);
        var nomad = await NomadRollout.ObserveCanariesAsync(client, service, candidate, cfg.AutoRevert, ct);
        // The canaries are the running allocations of the candidate version.
        return await GateOnConsulAsync(cfg, client, service, candidate, nomad, ct);
    }

    /// <summary>Changes nothing: Nomad's canary count is fixed. Returns the canaries' share of the allocations.</summary>
    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
    {
        using var client = BuildNomadClient(GetConfig(config));
        return await NomadRollout.CanaryShareAsync(client, service, candidate, ct);
    }

    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        using var client = BuildNomadClient(GetConfig(config));
        await _rollout.PromoteAsync(client, service, candidate, ct);
        return candidate;
    }

    /// <summary>Nothing to clean up: Nomad stops the old allocations itself once the canaries are promoted.</summary>
    public Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => Task.CompletedTask;

    // ── Publish ───────────────────────────────────────────────────────────────

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        using var client = BuildNomadClient(GetConfig(config));
        return await NomadLifecycle.ListManagedAsync(client, ct);
    }

    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        using var client = BuildNomadClient(GetConfig(config));
        await NomadLifecycle.DeleteServiceAsync(client, service, options, logger, ct);
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>([.. NomadLifecycle.DescribeKept(GetConfig(config).NomadNamespace, options), "Consul itself (service registrations go away with the jobs; Deployify writes no intentions or config entries)"]);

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
        return 
        [
            .. (await Generator.GenerateAsync(manifest, config, cfg, ct)).Select(job => new ServiceExplanation
            {
                Name = job.Name,
                Image = job.Image,
                ImageTag = job.ImageTag,
                Count = job.Count,
                Env = ResolvedEnvironment.ForDisplay(job.Env, job.SecretEnv),
                Ports = [.. job.Ports.Select(p => $"{p.Label}:{p.ContainerPort}/{p.Protocol}")],
                Dependencies = job.Dependencies,
                AdditionalInfo = new Dictionary<string, string>
                {
                    ["nomadNamespace"] = cfg.NomadNamespace,
                    ["datacenters"] = string.Join(", ", cfg.Datacenters),
                    ["consulAddress"] = cfg.EffectiveConsulAddress,
                    ["networkMode"] = "bridge (Consul Connect)",
                    ["upstreams"] = job.Upstreams.Count == 0
                        ? "none"
                        : string.Join(", ", job.Upstreams.Select(u =>
                            $"{u.DestinationName}→localhost:{u.LocalBindPort}")),
                    ["ingressGateway"] = job.ExposeViaIngressGateway
                        ? cfg.IngressGatewayName
                        : "disabled",
                    ["volumes"] = job.Volumes.Count == 0
                        ? "none"
                        : string.Join(", ", job.Volumes.Select(v => $"{v.Source}→{v.Target}{(v.ReadOnly ? " (read-only)" : "")}"))
                }
            })
        ];
    }

    // ── GetDependencies ───────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return 
        [
            .. (await Generator.GenerateAsync(manifest, config, cfg, ct))
                .SelectMany(job => job.Dependencies.Select(dep =>
                    new ServiceDependency { From = dep, To = job.Name }))
        ];
    }

    // ── Diff ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
        => await CompareWithClusterAsync(manifest, config, GetConfig(config), outputDirectory, ct);

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Creates the host volumes Nomad doesn't have yet, unless they come from the clients' configuration.</summary>
    private Task EnsureVolumesAsync(NomadClient client, NomadConsulTargetConfig cfg, IReadOnlyList<NomadVolume> volumes, CancellationToken ct)
        => cfg.CreateVolumes ? NomadVolumes.EnsureAsync(client, volumes, cfg.Datacenters, logger, ct, JobPollDelay) : Task.CompletedTask;

    /// <summary>The job's secret env vars with their values, for its Nomad Variable.</summary>
    private static Dictionary<string, string> SecretValues(ConsulJob job)
        => job.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);

    private bool _warnedLegacyKeys;

    private NomadConsulTargetConfig GetConfig(EnvironmentConfig config)
    {
        if (config.TargetConfig.TryGetValue("nomadconsul", out var raw) && raw is JsonElement el)
        {
            var cfg = el.Deserialize<NomadConsulTargetConfig>(TargetConfigJsonOptions.Default) ?? new NomadConsulTargetConfig();
            cfg.StateDirectory = config.StateDirectory;
            if (cfg.LegacyKeys.Count > 0 && !_warnedLegacyKeys)
            {
                _warnedLegacyKeys = true;
                logger.LogWarning(
                    "The nomadconsul settings {Keys} are deprecated: move them into the nomad and consul blocks ({Replacements}).",
                    string.Join(", ", cfg.LegacyKeys.Select(k => k.Key)),
                    string.Join(", ", cfg.LegacyKeys.Select(k => k.Replacement)));
            }

            return cfg;
        }

        return new NomadConsulTargetConfig { StateDirectory = config.StateDirectory };
    }

    private NomadClient BuildNomadClient(NomadConsulTargetConfig cfg)
    {
        var region = ApiConnection.NomadRegion(cfg.NomadRegion);
        var tls = ApiConnection.NomadTls(cfg.NomadCaCert, cfg.NomadCaPath, cfg.NomadClientCert, cfg.NomadClientKey,
            cfg.NomadTlsServerName, cfg.NomadTlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveNomadAddress, Secrets.Resolve(cfg.NomadToken, "NOMAD_TOKEN"),
            loggerFactory.CreateLogger<NomadClient>(), cfg.NomadNamespace,
            Secrets.Resolve(cfg.RegistryPassword, "DEPLOYIFY_REGISTRY_PASSWORD"), ApiConnection.Handler(tls, region), region);
    }

    private ConsulClient BuildConsulClient(NomadConsulTargetConfig cfg)
    {
        var tls = ApiConnection.ConsulTls(cfg.ConsulCaCert, cfg.ConsulCaPath, cfg.ConsulClientCert, cfg.ConsulClientKey,
            cfg.ConsulTlsServerName, cfg.ConsulTlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveConsulAddress, Secrets.Resolve(cfg.ConsulToken, "CONSUL_HTTP_TOKEN"), logger, ApiConnection.Handler(tls));
    }
}
