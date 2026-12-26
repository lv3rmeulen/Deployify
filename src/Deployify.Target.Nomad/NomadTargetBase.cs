using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ResourceSources;
using Deployify.Core.ServiceLogs;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>What the shared Nomad target code reads from a generated job (<see cref="NomadJob"/>, or Nomad + Consul's).</summary>
public interface INomadJobModel
{
    /// <summary>The service: the Aspire resource's name.</summary>
    string Name { get; }

    /// <summary>The job's ID in Nomad (see <see cref="NomadJobNames"/>).</summary>
    string JobId { get; }

    /// <summary>The number of allocations to run.</summary>
    int Count { get; }

    /// <summary>Secret env vars, kept in the job's Nomad Variable.</summary>
    Dictionary<string, ResolvedValue> SecretEnv { get; }

    /// <summary>Host volumes the task mounts.</summary>
    List<NomadVolume> Volumes { get; }

    /// <summary>The services this one depends on.</summary>
    List<string> Dependencies { get; }
}

/// <summary>What the shared Nomad target code reads from a target's settings.</summary>
public interface INomadTargetSettings
{
    /// <summary>The Nomad address requests go to: the setting, NOMAD_ADDR or localhost.</summary>
    string NomadApiAddress { get; }

    /// <summary>The Nomad namespace of the jobs.</summary>
    string JobNamespace { get; }

    /// <summary>What goes before the name of every job (see <see cref="NomadJobNames"/>); null for nothing.</summary>
    string? JobPrefix { get; }

    List<string> Datacenters { get; }

    /// <summary>Whether jobs carry <c>auto_revert</c>, so Nomad rolls a failed deployment back itself.</summary>
    bool AutoRevert { get; }

    /// <summary>Whether apply creates the host volumes Nomad doesn't have yet.</summary>
    bool CreateVolumes { get; }
}

/// <summary>
/// The deployment target behavior the Nomad and Nomad + Consul targets share: generating and
/// validating job files, planning against the cluster, applying with secret revisions and host
/// volumes, health-gated and canary rollouts, run-once jobs, logs, prune and destroy. A target
/// supplies its settings, its Nomad client and its job generator, and overrides what differs.
/// </summary>
public abstract class NomadTargetBase<TJob, TConfig>(ILogger logger, IPublisher publisher)
    : IDeploymentTarget, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IResourceSourceProvider, IServiceLogSource, IJobTarget
    where TJob : INomadJobModel
    where TConfig : INomadTargetSettings
{
    private readonly NomadRollout _rollout = new(logger);

    /// <summary>Logs for the target.</summary>
    protected ILogger Logger => logger;

    /// <summary>Waits between looks at a running job. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    /// <summary>The time a run is named after. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public abstract DeploymentTargetType TargetType { get; }
    public abstract string DisplayName { get; }

    // ── What a target supplies ────────────────────────────────────────────────

    /// <summary>The target's settings in <paramref name="config"/>.</summary>
    protected abstract TConfig GetConfig(EnvironmentConfig config);

    /// <summary>A client for the target's Nomad.</summary>
    protected abstract NomadClient BuildClient(TConfig cfg);

    /// <summary>The jobs of <paramref name="manifest"/>.</summary>
    protected abstract Task<IReadOnlyList<TJob>> GenerateJobsAsync(
        AspireManifest manifest, EnvironmentConfig config, TConfig cfg, CancellationToken ct);

    /// <summary>Writes <paramref name="job"/>'s job file into <paramref name="outputDirectory"/> and returns its path.</summary>
    protected abstract Task<string> WriteJobAsync(
        TJob job, EnvironmentConfig config, TConfig cfg, string outputDirectory, CancellationToken ct);

    /// <summary>What <c>deployify explain</c> shows for each job.</summary>
    public abstract Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default);

    // ── What a target may change ──────────────────────────────────────────────

    /// <summary>
    /// The health of a version Nomad has reported on (<paramref name="nomad"/>); a target can hold a
    /// healthy version back on more than Nomad knows. <paramref name="job"/> is the job's ID, which its
    /// service is registered as. Nomad's view by default.
    /// </summary>
    protected virtual Task<HealthObservation> GateHealthAsync(
        TConfig cfg, NomadClient client, string job, string revision, HealthObservation nomad, CancellationToken ct)
        => Task.FromResult(nomad);

    /// <summary>Why <paramref name="job"/> can't have a canary or blue-green rollout, or null. Never with a volume.</summary>
    protected virtual string? StrategyUnsupportedReason(TJob job) => NomadVolumes.StrategyUnsupportedReason(job.Volumes);

    /// <summary>What prune and destroy leave in place.</summary>
    protected virtual IReadOnlyList<string> DescribeKept(TConfig cfg, DeleteOptions options)
        => NomadLifecycle.DescribeKept(cfg.JobNamespace, options);

    /// <summary>Called once Nomad has accepted a job; nothing by default.</summary>
    protected virtual void OnSubmitted(TJob job, string evalId)
    {
    }

    public virtual async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        return await client.PingAsync(ct) ? (true, null) : (false, $"Cannot reach Nomad at {cfg.NomadApiAddress}. Is it running?");
    }

    // ── Run-once jobs ─────────────────────────────────────────────────────────

    /// <summary>A batch job registered under the job's name; see <see cref="NomadJobRuns"/>.</summary>
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var cfg = GetConfig(request.Config);
        var job = (await GenerateJobsAsync(request.Manifest, request.Config, cfg, ct)).FirstOrDefault(j => j.Name == request.Job);
        if (job is null)
        {
            return JobRunResult.Failed("not a Nomad job in this manifest");
        }

        var path = await WriteJobAsync(job, request.Config, cfg, Path.Combine(request.OutputDirectory, "jobs"), ct);
        using var client = BuildClient(cfg);
        try
        {
            await EnsureVolumesAsync(client, cfg, job.Volumes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message, job.Name);
        }

        return await NomadJobRuns.RunAsync(client, path, job.JobId, SecretValues(job), request, Clock(), JobPollDelay, ct);
    }

    // ── Generate, validate, plan, apply ───────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return [.. (await WriteJobsAsync(manifest, config, cfg, outputDirectory, ct)).Values];
    }

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var paths = await WriteJobsAsync(manifest, config, cfg, outputDirectory, ct);
        using var client = BuildClient(cfg);
        return await NomadValidation.ValidateAsync(client, cfg.NomadApiAddress, [.. paths.Values], ct);
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => PlanResult.FromDiff(await CompareWithClusterAsync(manifest, config, GetConfig(config), outputDirectory, ct));

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await CompareWithClusterAsync(manifest, config, GetConfig(config), outputDirectory, ct);

    /// <summary>
    /// Writes every job file (apply reads these) and asks Nomad what submitting each would
    /// change; plan and diff both use this, so they agree. A job that isn't running is Added;
    /// one Nomad's plan API reports no change for is Unchanged, otherwise Changed. When the
    /// plan call itself fails, Nomad can't be reached, or a job of that name isn't Deployify's,
    /// the job is Unknown, with the reason, rather than guessed.
    /// </summary>
    private async Task<List<DiffEntry>> CompareWithClusterAsync(
        AspireManifest manifest, EnvironmentConfig config, TConfig cfg, string outputDirectory, CancellationToken ct)
    {
        var jobs = await GenerateJobsAsync(manifest, config, cfg, ct);
        var paths = new Dictionary<string, string>();
        foreach (var job in jobs)
        {
            paths[job.Name] = await WriteJobAsync(job, config, cfg, outputDirectory, ct);
        }

        using var client = BuildClient(cfg);
        HashSet<string> running, managed;
        IReadOnlyDictionary<string, string> foreign;
        try
        {
            running = [.. await client.GetRunningJobNamesAsync(ct: ct)];
            managed = [.. await client.GetRunningJobNamesAsync(managedOnly: true, ct)];
            foreign = await client.GetForeignJobsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without Nomad nothing can be compared: every service is unknown, not new, so the plan
            // doesn't look like a first deploy, and no job is proposed for removal.
            logger.LogDebug("Could not reach Nomad at {Address}: {Message}", cfg.NomadApiAddress, ex.Message);
            var reason = $"could not reach Nomad at {cfg.NomadApiAddress}: {ex.Message}";
            return [.. jobs.Select(j => new DiffEntry { ServiceName = j.Name, Kind = DiffKind.Unknown, Reason = reason })];
        }

        var entries = new List<DiffEntry>();
        foreach (var job in jobs)
        {
            // Another team's or environment's job of the same name: apply refuses to replace it.
            if (foreign.TryGetValue(job.JobId, out var notOurs))
            {
                entries.Add(new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unknown, Reason = notOurs });
                continue;
            }

            if (!running.Contains(job.JobId))
            {
                entries.Add(new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Added });
                continue;
            }

            var (diffType, error) = await TryPlanAsync(client, job.JobId, paths[job.Name], SecretValues(job), ct);
            entries.Add(diffType switch
            {
                null => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unknown, Reason = error },
                "None" => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Unchanged },
                _ => new DiffEntry { ServiceName = job.Name, Kind = DiffKind.Changed, Field = "job spec" }
            });
        }

        // Only jobs Deployify created for this environment are candidates for deletion.
        foreach (var name in managed.Except(jobs.Select(j => j.JobId)))
        {
            entries.Add(new DiffEntry { ServiceName = client.Names.Service(name), Kind = DiffKind.Removed });
        }

        return entries;
    }

    /// <summary>
    /// Nomad's diff type ("None", "Added", "Edited"…), or null and the reason when the plan call fails.
    /// A job whose secrets changed is planned with the new revision of them, so it shows as changed.
    /// </summary>
    private async Task<(string? DiffType, string? Error)> TryPlanAsync(
        NomadClient client, string jobId, string jobPath, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
    {
        try
        {
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.PeekAsync(client, jobId, secrets, ct) : null;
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
        var jobs = await GenerateJobsAsync(manifest, config, cfg, ct);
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
        NomadClient client, TConfig cfg, TJob job, string outputDirectory, CancellationToken ct)
    {
        // Read the file plan already wrote — do not regenerate
        var jobPath = Path.Combine(outputDirectory, NomadJobFile.FileName(job.JobId));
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
            await NomadJobRuns.RemoveEndedRunAsync(client, job.JobId, logger, ct);

            // Volumes first: Nomad can only place the job on the node that has them.
            await EnsureVolumesAsync(client, cfg, job.Volumes, ct);

            // Secrets first: the new job version's template reads them when its tasks start. The
            // running version keeps reading its own revision, so it doesn't restart.
            var secrets = SecretValues(job);
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.StageAsync(client, job.JobId, secrets, ct) : null;
            var evalId = await client.SubmitJobAsync(jobPath, revision, ct);
            OnSubmitted(job, evalId);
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
        return Renamed(await _rollout.CaptureAsync(client, cfg.JobNamespace, client.Names.JobId(service), ct), service);
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var job = (await GenerateJobsAsync(manifest, config, cfg, ct)).FirstOrDefault(j => j.Name == service);
        if (job is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "not a Nomad job in this manifest" };
        }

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
            Revision = await NomadRollout.CurrentVersionAsync(client, job.JobId, ct)
        };
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        var job = client.Names.JobId(service);
        var nomad = await _rollout.ObserveAsync(client, cfg.JobNamespace, job, revision, cfg.AutoRevert, ct);
        return await GateHealthAsync(cfg, client, job, revision, nomad, ct);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        using var client = BuildClient(cfg);
        return await _rollout.RestoreAsync(
            client, cfg.JobNamespace, Renamed(snapshot, client.Names.JobId(snapshot.ServiceName)), ct);
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(GetConfig(config).AutoRevert);

    // ── Canary and blue-green: Nomad's own canaries, promoted by Deployify ────

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    /// <summary>The canary count is in the job's update block, so the share is fixed for the whole rollout.</summary>
    public TrafficPrecision Precision => TrafficPrecision.Fixed;

    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
        => (await GenerateJobsAsync(manifest, config, GetConfig(config), ct)).FirstOrDefault(j => j.Name == service) is { } job
            ? StrategyUnsupportedReason(job)
            : null;

    /// <summary>Nomad only starts canaries next to allocations that they are to replace.</summary>
    public async Task<string?> GetDirectDeployReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        if ((await GenerateJobsAsync(manifest, config, cfg, ct)).FirstOrDefault(j => j.Name == service) is not { } job)
        {
            return null;
        }

        if (job.Count == 0)
        {
            return "scaled to 0";
        }

        using var client = BuildClient(cfg);
        return await client.GetJobAsync(job.JobId, ct) is { Count: 0 } ? "scaled up from 0" : null;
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
        using var client = BuildClient(cfg);
        var job = client.Names.JobId(service);
        var nomad = await NomadRollout.ObserveCanariesAsync(client, job, candidate, cfg.AutoRevert, ct);
        // The canaries are the running allocations of the candidate version.
        return await GateHealthAsync(cfg, client, job, candidate, nomad, ct);
    }

    /// <summary>Changes nothing: Nomad's canary count is fixed. Returns the canaries' share of the allocations.</summary>
    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        return await NomadRollout.CanaryShareAsync(client, client.Names.JobId(service), candidate, ct);
    }

    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        await _rollout.PromoteAsync(client, client.Names.JobId(service), candidate, ct);
        return candidate;
    }

    /// <summary>Nothing to clean up: Nomad stops the old allocations itself once the canaries are promoted.</summary>
    public Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => Task.CompletedTask;

    // ── Logs, prune and destroy, publish, dependencies ────────────────────────

    /// <summary>The job's main task in each running allocation, read through the client filesystem API.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var client = BuildClient(GetConfig(config));
        await foreach (var line in NomadLogs.ReadAsync(client, client.Names.JobId(query.Service), query, ct))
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
        await NomadLifecycle.DeleteServiceAsync(client, client.Names.JobId(service), options, logger, ct);
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Task.FromResult(DescribeKept(GetConfig(config), options));

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        =>
        [
            .. (await GenerateJobsAsync(manifest, config, GetConfig(config), ct))
                .SelectMany(j => j.Dependencies.Select(dep => new ServiceDependency { From = dep, To = j.Name }))
        ];

    /// <summary>The environment's jobs and allocations, for <c>deployify dashboard</c>.</summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    {
        var cfg = GetConfig(config);
        return new NomadResourceSource(BuildClient(cfg), cfg, options, loggers.CreateLogger<NomadResourceSource>());
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// <paramref name="snapshot"/> under another name. The rollout knows a job by its ID; the engine and
    /// the journal know it by its service.
    /// </summary>
    private static ServiceSnapshot Renamed(ServiceSnapshot snapshot, string name)
        => new() { ServiceName = name, Existed = snapshot.Existed, Revision = snapshot.Revision, Data = snapshot.Data };

    /// <summary>For explain: each volume and where it is mounted.</summary>
    protected static string DescribeVolumes(IReadOnlyList<NomadVolume> volumes)
        => volumes.Count == 0 ? "none" : string.Join(", ", volumes.Select(v => $"{v.Source}→{v.Target}{(v.ReadOnly ? " (read-only)" : "")}"));

    private async Task<Dictionary<string, string>> WriteJobsAsync(
        AspireManifest manifest, EnvironmentConfig config, TConfig cfg, string outputDirectory, CancellationToken ct)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var job in await GenerateJobsAsync(manifest, config, cfg, ct))
        {
            paths[job.Name] = await WriteJobAsync(job, config, cfg, outputDirectory, ct);
        }

        return paths;
    }

    /// <summary>Creates the host volumes Nomad doesn't have yet, unless they come from the clients' configuration.</summary>
    private Task EnsureVolumesAsync(NomadClient client, TConfig cfg, IReadOnlyList<NomadVolume> volumes, CancellationToken ct)
        => cfg.CreateVolumes ? NomadVolumes.EnsureAsync(client, volumes, cfg.Datacenters, logger, ct, JobPollDelay) : Task.CompletedTask;

    /// <summary>The job's secret env vars with their values, for its Nomad Variable.</summary>
    private static Dictionary<string, string> SecretValues(TJob job)
        => job.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal);
}
