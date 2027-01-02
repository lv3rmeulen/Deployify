using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.CloudRun;

/// <summary>
/// Run-once jobs on Cloud Run: a Cloud Run job of the job's name in the same project, region and
/// network (so it reaches private services the way a service would), replaced from its spec and
/// executed once on every apply. Its secrets come from Secret Manager like a service's.
/// </summary>
public sealed partial class CloudRunDeploymentTarget : IJobTarget
{
    /// <summary>Waits between looks at a running execution. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long past its timeout a run is waited for before it is cancelled. Replaced in tests.</summary>
    internal TimeSpan JobDeadlineGrace { get; init; } = TimeSpan.FromMinutes(2);

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        if (!await GcloudClient.IsAvailableAsync(Processes, ct))
        {
            return JobRunResult.Failed("gcloud not found on PATH.");
        }

        var cfg = await WithSecretProjectAsync(GetConfig(request.Config), request.Config, ct);
        var svc = (await _generator.GenerateAsync(request.Manifest, request.Config, cfg, await ProjectNumberAsync(cfg, ct), ct, job: request.Job))
            .FirstOrDefault(s => s.Name == request.Job);
        if (svc is null)
        {
            return JobRunResult.Failed("not a Cloud Run workload in this manifest");
        }

        if (svc.SecretEnv.Count > 0 && request.Config.Secrets.Backend != SecretBackendType.GcpSecretManager)
        {
            return JobRunResult.Failed("it has secret values, and Cloud Run reads secrets from Secret Manager: set secrets.backend to GcpSecretManager.");
        }

        var client = Client(cfg);
        string execution;
        try
        {
            // Before anything changes: the service and the job of this name must be this environment's, if they exist.
            var service = await client.DescribeAsync(svc.Name, ct);
            if (service is not null && !IsOurs(service, cfg))
            {
                return JobRunResult.Failed(
                    $"a Cloud Run service named {svc.Name} is in {cfg.ProjectId} ({cfg.Region}), and it isn't one this environment " +
                    $"deployed ({Owner(service)}). A job of the same name would replace it. Remove it yourself if it is no " +
                    "longer needed, or run this project under another name.");
            }

            if (await client.DescribeJobAsync(svc.Name, ct) is { } existing && !IsOurs(existing, cfg))
            {
                return JobRunResult.Failed(
                    $"a Cloud Run job named {svc.Name} is in {cfg.ProjectId} ({cfg.Region}), and it isn't one this environment " +
                    $"created ({Owner(existing)}). Remove it yourself if it is no longer needed, or run this project under another name.");
            }

            var versions = await SyncSecretsAsync(svc, request.Config, cfg, ct);
            var spec = CloudRunManifestGenerator.BuildJobSpec(svc, cfg, SecretPrefix(request.Config), versions, request.Timeout);
            var dir = Path.Combine(request.OutputDirectory, "jobs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, CloudRunManifestGenerator.JobSpecFileName(svc.Name));
            await File.WriteAllTextAsync(path, spec.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                new UTF8Encoding(false), ct);

            // This environment's service of this name (from when the job ran as one) would keep running it.
            if (service is not null)
            {
                await client.DeleteServiceAsync(svc.Name, ct);
                request.OnProgress?.Invoke($"removed Cloud Run service {svc.Name} from when it ran as a service");
            }

            await client.ReplaceJobAsync(path, ct);
            execution = await client.ExecuteJobAsync(svc.Name, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        request.OnProgress?.Invoke($"started execution {execution}");

        // The task stops itself at timeoutSeconds; this is the backstop.
        var deadline = DateTimeOffset.UtcNow + request.Timeout + JobDeadlineGrace;
        var watch = new JobRunWatch(request, JobRunWatch.CloudLostAfter);
        Task<CloudRunExecutionStatus?> Look() => watch.LookAsync(() => client.DescribeExecutionAsync(execution, ct), ct);
        async Task<JobRunResult> EndedAsync(CloudRunExecutionStatus status)
            => status.Succeeded
                ? JobRunResult.Succeeded(execution)
                : JobRunResult.Failed(status.Message ?? "the execution failed", execution, await LogsAsync(client, cfg, svc.Name, execution));

        var lookedAgain = false;
        try
        {
            while (true)
            {
                var status = await Look();
                if (status is { Done: true })
                {
                    return await EndedAsync(status);
                }

                if (watch.Lost || DateTimeOffset.UtcNow >= deadline)
                {
                    // The run may have ended since that look, while the deadline passed: look again before cancelling it.
                    if (!watch.Lost && !lookedAgain)
                    {
                        lookedAgain = true;
                        continue;
                    }

                    var reason = await watch.GiveUpAsync("Cloud Run no longer knows the execution", "still running",
                        () => client.CancelExecutionAsync(execution, CancellationToken.None));

                    // And after: one that ended on its own before the cancel reached it is reported as it ended.
                    if (!watch.Lost && await Look() is { Done: true, Cancelled: false } endedFirst)
                    {
                        return await EndedAsync(endedFirst);
                    }

                    return JobRunResult.Failed(reason, execution, await LogsAsync(client, cfg, svc.Name, execution));
                }

                await JobPollDelay(JobPollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Ctrl+C, a canceled CI job or a lost state lock: the execution would go on with nobody watching it, and the
            // next apply could start a second one next to it.
            try
            {
                await client.CancelExecutionAsync(execution, CancellationToken.None);
                request.OnProgress?.Invoke($"canceled execution {execution}: the run was canceled");
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not cancel execution {Execution} of the canceled job {Job}: {Message}", execution, svc.Name, ex.Message);
            }

            throw;
        }
    }

    /// <summary>The execution's last log lines from Cloud Logging, oldest first; null when there are none.</summary>
    private static async Task<string?> LogsAsync(GcloudClient client, CloudRunTargetConfig cfg, string job, string execution)
    {
        try
        {
            var filter = $"resource.type=\"cloud_run_job\" AND resource.labels.job_name=\"{client.Name(job)}\" AND " +
                         $"resource.labels.location=\"{cfg.Region}\" AND labels.\"run.googleapis.com/execution_name\"=\"{execution}\"";
            var lines = CloudRunLogs.Parse(await client.ReadLogsAsync(filter, 50, longAgo: false, CancellationToken.None))
                .Select(l => l.Text).Reverse().ToList();
            return lines.Count == 0 ? null : string.Join('\n', lines);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string Owner(CloudRunServiceStatus resource)
        => !resource.Labels.TryGetValue(CloudRunManifestGenerator.ManagedByLabel, out var managedBy) ||
           managedBy != CloudRunManifestGenerator.ManagedByValue
            ? "it has no deployify-managed-by label"
            : $"it belongs to the Deployify environment '{resource.Labels.GetValueOrDefault(CloudRunManifestGenerator.EnvironmentLabel)}'";
}
