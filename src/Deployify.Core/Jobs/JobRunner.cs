using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;

namespace Deployify.Core.Jobs;

/// <summary>Runs a <see cref="JobPlan"/>'s jobs, and applies a manifest that has jobs.</summary>
public static class JobRunner
{
    /// <summary>
    /// The message for a target that can't run the jobs, or can't schedule them; null when it can (or there are none).
    /// Deploys stop on it before anything changes.
    /// </summary>
    public static string? Unsupported(IDeploymentTarget target, JobPlan plan)
        => plan.HasJobs && target.GetCapability<IJobTarget>() is null
            ? $"{target.DisplayName} can't run run-once jobs yet, and this app has {Names(plan)}. " +
              $"Set serviceOverrides.{plan.Jobs[0].Name}.runOnce to false to deploy it as a service instead, " +
              "or run it yourself before deploying."
            : plan.Scheduled.Count > 0 && target.GetCapability<IScheduledJobTarget>() is null
                ? $"{target.DisplayName} can't run scheduled jobs yet, and '{plan.Scheduled[0].Name}' is one. Set " +
                  $"serviceOverrides.{plan.Scheduled[0].Name}.runOnce to false to deploy it as a service instead, or to true to run it on every apply."
                : null;

    /// <summary>
    /// Runs every job in <paramref name="plan"/>'s order, stopping at the first failure. Returns
    /// one result per job that ran.
    /// </summary>
    public static async Task<IReadOnlyList<DeploymentResult>> RunJobsAsync(
        IDeploymentTarget target, AspireManifest manifest, EnvironmentConfig config, string outputDirectory,
        JobPlan plan, Action<RolloutProgress>? report, CancellationToken ct)
    {
        var results = new List<DeploymentResult>();
        if (!plan.HasJobs)
        {
            return results;
        }

        var jobs = target.GetCapability<IJobTarget>()
                   ?? throw new InvalidOperationException(Unsupported(target, plan));
        foreach (var job in plan.Jobs)
        {
            report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, job.Name,
                $"running job (timeout {HealthGate.Format(job.Timeout)})"));
            JobRunResult run;
            try
            {
                run = await jobs.RunJobAsync(new JobRunRequest
                {
                    Manifest = manifest.ForJob(job.Name),
                    Config = config,
                    OutputDirectory = outputDirectory,
                    Job = job.Name,
                    Timeout = job.Timeout,
                    OnProgress = line => report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, job.Name, line))
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                run = JobRunResult.Failed(ex.Message);
            }

            if (!string.IsNullOrWhiteSpace(run.Logs) && !run.Success)
            {
                foreach (var line in run.Logs.TrimEnd().Split('\n').TakeLast(20))
                {
                    report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, job.Name, $"| {line.TrimEnd('\r')}"));
                }
            }

            var id = run.RunId is null ? null : $"job {run.RunId}";
            if (run.Success)
            {
                report?.Invoke(new RolloutProgress(RolloutProgressKind.Success, job.Name,
                    "job completed" + (run.Detail is { Length: > 0 } d ? $" ({d})" : "")));
                results.Add(new DeploymentResult { ServiceName = job.Name, DeploymentId = id, Success = true });
                continue;
            }

            var error = $"job failed: {run.Detail ?? "no reason given"}";
            report?.Invoke(new RolloutProgress(RolloutProgressKind.Error, job.Name, error));
            results.Add(new DeploymentResult { ServiceName = job.Name, DeploymentId = id, Success = false, Error = error });
            break;
        }

        return results;
    }

    /// <summary>
    /// Deploys the scheduled jobs, stopping at the first failure. Run once every service is deployed. Returns one
    /// result per job it deployed.
    /// </summary>
    public static async Task<IReadOnlyList<DeploymentResult>> DeployScheduledAsync(
        IDeploymentTarget target, AspireManifest manifest, EnvironmentConfig config, string outputDirectory,
        JobPlan plan, Action<RolloutProgress>? report, CancellationToken ct)
    {
        var results = new List<DeploymentResult>();
        if (plan.Scheduled.Count == 0)
        {
            return results;
        }

        var jobs = target.GetCapability<IScheduledJobTarget>()
                   ?? throw new InvalidOperationException(Unsupported(target, plan));
        foreach (var job in plan.Scheduled)
        {
            report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, job.Name, $"deploying scheduled job ({job.Schedule} UTC)"));
            JobRunResult deployed;
            try
            {
                deployed = await jobs.DeployScheduledJobAsync(new ScheduledJobRequest
                {
                    Manifest = manifest.ForJob(job.Name),
                    Config = config,
                    OutputDirectory = outputDirectory,
                    Job = job.Name,
                    Schedule = job.Schedule!,
                    Timeout = job.Timeout,
                    OnProgress = line => report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, job.Name, line))
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                deployed = JobRunResult.Failed(ex.Message);
            }

            var error = deployed.Success ? null : $"scheduled job not deployed: {deployed.Detail ?? "no reason given"}";
            report?.Invoke(new RolloutProgress(deployed.Success ? RolloutProgressKind.Success : RolloutProgressKind.Error, job.Name,
                error ?? "scheduled job deployed"));
            results.Add(new DeploymentResult { ServiceName = job.Name, DeploymentId = deployed.RunId, Success = deployed.Success, Error = error });
            if (!deployed.Success)
            {
                break;
            }
        }

        return results;
    }

    /// <summary>
    /// A plain apply (no health-gated rollout) of a manifest with jobs: the services the jobs
    /// need, one at a time and each waited on until healthy where the target can tell; then the
    /// jobs; then the target's own apply of everything, which leaves those first services as they
    /// are; then the scheduled jobs. Without jobs it is just <see cref="IDeploymentTarget.ApplyAsync"/>. A failure stops
    /// the apply where it is: nothing after a failed job is deployed.
    /// </summary>
    public static async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        IDeploymentTarget target, AspireManifest manifest, EnvironmentConfig config, string outputDirectory,
        JobPlan? plan, Action<RolloutProgress>? report = null, RolloutOptions? options = null, CancellationToken ct = default)
    {
        if (target.GetCapability<IInfrastructureTarget>() is { } infrastructure)
        {
            await infrastructure.ProvisionAsync(new InfrastructureRequest
            {
                Manifest = manifest, Config = config, OutputDirectory = outputDirectory,
                OnProgress = (resource, message) => report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, resource, message))
            }, ct);
        }

        if (plan is not { HasJobs: true })
        {
            return await WithScheduledAsync(await target.ApplyAsync(manifest, config, outputDirectory, ct));
        }

        options ??= new RolloutOptions();
        var results = new List<DeploymentResult>();
        if (plan.Prerequisites.Count > 0)
        {
            var rollout = target.GetCapability<IRolloutTarget>()
                          ?? throw new InvalidOperationException(
                              $"{target.DisplayName} can't deploy single services, which jobs need first ({string.Join(", ", plan.Prerequisites)}).");
            var unavailable = await rollout.GetUnavailableReasonAsync(config, ct);
            if (unavailable is not null)
            {
                report?.Invoke(new RolloutProgress(RolloutProgressKind.Warning, null,
                    $"Can't check health ({unavailable}): the jobs start once their services are deployed, without waiting for them to be healthy."));
            }

            var waves = RolloutPlanner.Waves(plan.Prerequisites, await target.GetDependenciesAsync(manifest, config, ct));
            foreach (var service in waves.SelectMany(w => w))
            {
                report?.Invoke(new RolloutProgress(RolloutProgressKind.Info, service, "deploying before the jobs"));
                AppliedRevision applied;
                try
                {
                    applied = await rollout.ApplyServiceAsync(manifest, config, outputDirectory, service, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    applied = new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
                }

                if (!applied.Success || applied.Revision is null)
                {
                    results.Add(new DeploymentResult
                    {
                        ServiceName = service, Success = false, Error = applied.Error ?? "the target reported no revision"
                    });
                    return results;
                }

                if (unavailable is null)
                {
                    var gate = await HealthGate.WaitAsync(rollout, config, service, applied.Revision, options.HealthTimeout, options, ct: ct);
                    if (gate.Outcome != GateOutcome.Healthy)
                    {
                        results.Add(new DeploymentResult
                        {
                            ServiceName = service, DeploymentId = applied.Revision, Success = false,
                            Error = $"not healthy, so the jobs didn't run: {gate.Detail}"
                        });
                        return results;
                    }
                }

                results.Add(new DeploymentResult { ServiceName = service, DeploymentId = applied.Revision, Success = true });
            }
        }

        var jobs = await RunJobsAsync(target, manifest, config, outputDirectory, plan, report, ct);
        if (jobs.Any(j => !j.Success))
        {
            report?.Invoke(new RolloutProgress(RolloutProgressKind.Error, null,
                "A job failed, so the services that come after it were not deployed."));
            return [.. results, .. jobs];
        }

        var rest = await target.ApplyAsync(manifest, config, outputDirectory, ct);
        var restNames = rest.Select(r => r.ServiceName).ToHashSet(StringComparer.Ordinal);
        return await WithScheduledAsync([.. jobs, .. results.Where(r => !restNames.Contains(r.ServiceName)), .. rest]);

        async Task<IReadOnlyList<DeploymentResult>> WithScheduledAsync(IReadOnlyList<DeploymentResult> applied)
        {
            if (plan is not { Scheduled.Count: > 0 })
            {
                return applied;
            }

            if (applied.Any(r => !r.Success))
            {
                report?.Invoke(new RolloutProgress(RolloutProgressKind.Warning, null,
                    "A service failed, so the scheduled jobs were not deployed."));
                return applied;
            }

            return [.. applied, .. await DeployScheduledAsync(target, manifest, config, outputDirectory, plan, report, ct)];
        }
    }

    private static string Names(JobPlan plan)
        => plan.Jobs.Count == 1
            ? $"one: '{plan.Jobs[0].Name}'"
            : $"{plan.Jobs.Count}: {string.Join(", ", plan.Jobs.Select(j => $"'{j.Name}'"))}";
}
