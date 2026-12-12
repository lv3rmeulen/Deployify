using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// Run-once jobs on ECS: the job's task definition (the family a service of that name would
/// have, with its secrets synced the same way) is started once with <c>ecs run-task</c> on the
/// services' subnets and security groups, and watched until it stops. Standalone tasks can't use
/// Service Connect, so a job reaches what it uses through addresses outside it (an RDS endpoint).
/// </summary>
public sealed partial class EcsDeploymentTarget : IJobTarget
{
    /// <summary>Waits between looks at a running task. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(6);

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var cfg = GetConfig(request.Config);
        var svc = (await _generator.GenerateAsync(request.Manifest, request.Config, cfg, ct)).FirstOrDefault(s => s.Name == request.Job);
        if (svc is null)
        {
            return JobRunResult.Failed("not an ECS service in this manifest");
        }

        if (cfg.ServiceConnectNamespace is not null && request.Manifest.Resources[request.Job].References is { Count: > 0 })
        {
            request.OnProgress?.Invoke("note: a standalone task can't use Service Connect, so it can't reach other services in the cluster by name");
        }

        var client = ClientFor(cfg);
        string taskArn;
        try
        {
            var path = await _generator.WriteTaskDefinitionAsync(svc, request.Config, cfg, Path.Combine(request.OutputDirectory, "jobs"), ct);
            var taskDefinition = await RegisterTaskDefinitionAsync(svc, request.Config, cfg, client, path, ct);

            // A service of this name (from when the job ran as one) would keep running it.
            if (await client.DescribeServiceAsync(svc.Name, ct) is { Status: "ACTIVE" })
            {
                await client.DeleteServiceAsync(svc.Name, ct);
                request.OnProgress?.Invoke($"removed ECS service {svc.Name} from when it ran as a service");
            }

            // ECS allows 36 characters in startedBy.
            var startedBy = $"deployify-job/{svc.Name}";
            taskArn = await client.RunTaskAsync(taskDefinition, startedBy.Length > 36 ? startedBy[..36] : startedBy, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        var taskId = taskArn[(taskArn.LastIndexOf('/') + 1)..];
        request.OnProgress?.Invoke($"started task {taskId}");
        var deadline = DateTimeOffset.UtcNow + request.Timeout;
        while (true)
        {
            var status = await client.DescribeTaskAsync(taskArn, svc.Name, ct);
            if (status is { Stopped: true })
            {
                if (status.ExitCode == 0)
                {
                    return JobRunResult.Succeeded(taskId);
                }

                return JobRunResult.Failed(
                    status.ExitCode is { } code
                        ? $"exited with code {code.ToString(CultureInfo.InvariantCulture)}" + (status.Reason is { } r ? $" ({r})" : "")
                        : status.Reason ?? "the task stopped without an exit code",
                    taskId, await LogsAsync(client, svc.Name, taskId));
            }

            if (status is null || DateTimeOffset.UtcNow >= deadline)
            {
                try
                {
                    await client.StopTaskAsync(taskArn, "Deployify: run-once job timed out", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Could not stop task {Task}: {Message}", taskId, ex.Message);
                }

                return JobRunResult.Failed(status is null
                        ? "ECS no longer knows the task"
                        : $"still {status.LastStatus.ToLowerInvariant()} after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min; the task was stopped",
                    taskId, await LogsAsync(client, svc.Name, taskId));
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    /// <summary>The task's last log lines: stream <c>{prefix}/{container}/{task id}</c> of the CloudWatch log group.</summary>
    private static async Task<string?> LogsAsync(EcsCliClient client, string name, string taskId)
    {
        try
        {
            var events = await client.GetLogEventsAsync($"{name}/{name}/{taskId}", 50, null, CancellationToken.None);
            return events.Count == 0 ? null : string.Join('\n', events.Select(e => e.Message.TrimEnd()));
        }
        catch (Exception)
        {
            return null;
        }
    }
}
