using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Jobs on Azure Container Apps: a Container Apps job of the job's name in the same environment (so it reaches
/// the apps by name). Apply starts a run-once job and waits for it; Azure starts a scheduled one. Its container,
/// secrets (Key Vault included), registry and identity are what an app of that name would get.
/// </summary>
public sealed partial class AcaDeploymentTarget : IJobTarget, IScheduledJobTarget
{
    /// <summary>Waits between looks at a running execution. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long past its timeout a run is waited for before it is stopped. Replaced in tests.</summary>
    internal TimeSpan JobDeadlineGrace { get; init; } = TimeSpan.FromMinutes(2);

    public async Task<JobRunResult> DeployScheduledJobAsync(ScheduledJobRequest request, CancellationToken ct = default)
    {
        var (_, _, failure) = await DeployJobAsync(request.Manifest, request.Config, request.OutputDirectory, request.Job,
            request.Timeout, request.Schedule, request.OnProgress, ct);
        return failure ?? JobRunResult.Succeeded(runId: null);
    }

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var (app, client, failure) = await DeployJobAsync(request.Manifest, request.Config, request.OutputDirectory, request.Job,
            request.Timeout, schedule: null, request.OnProgress, ct);
        if (failure is not null)
        {
            return failure;
        }

        string execution;
        try
        {
            execution = await client!.StartJobAsync(app!.Name, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        request.OnProgress?.Invoke($"started execution {execution}");

        // Container Apps stops the replica itself at replicaTimeout; this is the backstop.
        var deadline = DateTimeOffset.UtcNow + request.Timeout + JobDeadlineGrace;
        var watch = new JobRunWatch(request, JobRunWatch.CloudLostAfter);
        Task<string?> Look() => watch.LookAsync(() => client.GetJobExecutionStatusAsync(app.Name, execution, ct), ct);
        while (true)
        {
            var status = await Look();
            if (Ended(status, execution) is { } ended)
            {
                return ended;
            }

            if (watch.Lost || DateTimeOffset.UtcNow >= deadline)
            {
                // The run may have ended since that look, while the deadline passed: look again before stopping it.
                if (!watch.Lost)
                {
                    status = await Look() ?? status;
                    if (Ended(status, execution) is { } justEnded)
                    {
                        return justEnded;
                    }
                }

                var reason = await watch.GiveUpAsync("Azure no longer knows the execution", $"still {status?.ToLowerInvariant()}",
                    () => client.StopJobExecutionAsync(app.Name, execution, CancellationToken.None));

                // And after: one that ended on its own before the stop reached it is reported as it ended,
                // not as stopped. "Stopped" now is the stop's own doing.
                if (!watch.Lost && await Look() is { } after and not "Stopped" && Ended(after, execution) is { } endedFirst)
                {
                    return endedFirst;
                }

                return JobRunResult.Failed(reason, execution);
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    /// <summary>
    /// Creates or updates the Container Apps job, without starting it, or says why not. Nothing changes when an app or job of its
    /// name isn't this environment's.
    /// </summary>
    private async Task<(AcaApp? App, AcaCliClient? Client, JobRunResult? Failure)> DeployJobAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string name, TimeSpan timeout, string? schedule,
        Action<string>? onProgress, CancellationToken ct)
    {
        var cfg = GetConfig(config);
        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            cfg.SubscriptionId = await Client(cfg).GetCurrentSubscriptionAsync(ct) ?? string.Empty;
        }

        var app = (await _generator.GenerateAsync(manifest, config, cfg, ct)).FirstOrDefault(a => a.Name == name);
        if (app is null)
        {
            return (null, null, JobRunResult.Failed("not a Container App in this manifest"));
        }

        var client = Client(cfg);
        try
        {
            var spec = await _generator.WriteJobSpecAsync(app, config, cfg, Path.Combine(outputDirectory, "jobs"),
                timeout, ct, schedule);

            // Before anything changes: the app and the job of this name must be this environment's, if they exist.
            var service = (await client.ListAppsAsync(ct)).FirstOrDefault(a => a.Service == app.Name);
            if (service is not null && !AcaOwnership.IsOurs(service.Managed, service.Environment, cfg.DeployifyEnvironment))
            {
                return Refused(
                    $"a Container App named {client.App(app.Name)} is in {cfg.ResourceGroup}, and it isn't one this environment " +
                    $"deployed ({Owner(service.Managed, service.Environment)}). A job of the same name would replace it. Remove " +
                    "it yourself if it is no longer needed, or set appPrefix so this environment's names differ.");
            }

            var job = await client.GetJobOwnershipAsync(app.Name, ct);
            if (job.Exists && !AcaOwnership.IsOurs(job.Managed, job.Environment, cfg.DeployifyEnvironment))
            {
                return Refused(
                    $"a Container Apps job named {client.App(app.Name)} is in {cfg.ResourceGroup}, and it isn't one this " +
                    $"environment created ({Owner(job.Managed, job.Environment)}). Remove it yourself if it is no longer " +
                    "needed, or set appPrefix so this environment's names differ.");
            }

            await EnsureEnvironmentAsync(cfg, client, ct);
            await EnsureVolumesAsync(app, cfg, client, ct);
            await SyncSecretsAsync(app, config, cfg, KeyVaultClientFactory(cfg.SubscriptionId), ct);

            // This environment's app of this name (from when the job ran as a service) would keep running it.
            if (service is not null)
            {
                await client.DeleteAppAsync(app.Name, ct);
                onProgress?.Invoke($"removed Container App {app.Name} from when it ran as a service");
            }

            // Azure doesn't say that a job can change what starts it, so one that does is made anew,
            // once everything it needs is there.
            var trigger = schedule is null ? "Manual" : "Schedule";
            if (job.Exists && await client.GetJobTriggerAsync(app.Name, ct) is ("Manual" or "Schedule" or "Event") and var current && current != trigger)
            {
                await client.DeleteJobAsync(app.Name, ct);
                onProgress?.Invoke($"removed Container Apps job {app.Name}, to make it anew as a {(schedule is null ? "run-once" : "scheduled")} one");
            }

            var granted = await EnsureSystemIdentityAsync(app, config, cfg, client, spec, job: true, ct);
            await DeployGrantedAsync(app.Name, granted, () => client.DeployJobAsync(spec, app.Name, ct), ct);
            return (app, client, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Refused(ex.Message);
        }

        static (AcaApp?, AcaCliClient?, JobRunResult?) Refused(string reason) => (null, null, JobRunResult.Failed(reason));
    }

    /// <summary>How the execution ended, for a final status; null while it runs (or its status is unknown).</summary>
    private static JobRunResult? Ended(string? status, string execution) => status switch
    {
        "Succeeded" => JobRunResult.Succeeded(execution),
        "Failed" or "Degraded" or "Stopped" => JobRunResult.Failed(
            $"execution {status.ToLowerInvariant()}; its output is in the environment's Log Analytics workspace " +
            "(or use 'az containerapp job logs show' from the containerapp extension)",
            execution),
        _ => null
    };

    private static string Owner(bool managed, string? environment)
        => !managed ? "it has no deployify-managed-by tag" : $"it belongs to the Deployify environment '{environment}'";
}
