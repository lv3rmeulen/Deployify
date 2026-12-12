using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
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

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        if (!await GcloudClient.IsAvailableAsync(Processes, ct))
        {
            return JobRunResult.Failed("gcloud not found on PATH.");
        }

        var cfg = GetConfig(request.Config);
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
            var versions = await SyncSecretsAsync(svc, request.Config, cfg, ct);
            var spec = CloudRunManifestGenerator.BuildJobSpec(svc, cfg, SecretPrefix(request.Config), versions, request.Timeout);
            var dir = Path.Combine(request.OutputDirectory, "jobs");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, CloudRunManifestGenerator.JobSpecFileName(svc.Name));
            await File.WriteAllTextAsync(path, spec.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                new UTF8Encoding(false), ct);

            // The service of this name (from when the job ran as one) would keep running it.
            if (await client.DescribeAsync(svc.Name, ct) is not null)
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
        var deadline = DateTimeOffset.UtcNow + request.Timeout + TimeSpan.FromMinutes(2);
        while (true)
        {
            var status = await client.DescribeExecutionAsync(execution, ct);
            if (status is { Done: true })
            {
                return status.Succeeded
                    ? JobRunResult.Succeeded(execution)
                    : JobRunResult.Failed(status.Message ?? "the execution failed", execution, await LogsAsync(client, cfg, svc.Name, execution));
            }

            if (status is null || DateTimeOffset.UtcNow >= deadline)
            {
                try
                {
                    await client.CancelExecutionAsync(execution, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Could not cancel execution {Execution}: {Message}", execution, ex.Message);
                }

                return JobRunResult.Failed(status is null
                    ? "Cloud Run no longer knows the execution"
                    : $"still running after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min; it was cancelled",
                    execution, await LogsAsync(client, cfg, svc.Name, execution));
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    /// <summary>The execution's last log lines from Cloud Logging, oldest first; null when there are none.</summary>
    private static async Task<string?> LogsAsync(GcloudClient client, CloudRunTargetConfig cfg, string job, string execution)
    {
        try
        {
            var filter = $"resource.type=\"cloud_run_job\" AND resource.labels.job_name=\"{job}\" AND " +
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
}
