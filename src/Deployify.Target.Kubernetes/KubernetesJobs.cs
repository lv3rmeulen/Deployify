using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Target.Kubernetes.Manifests;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Run-once jobs on Kubernetes: each run is a <c>batch/v1</c> Job in the job's own namespace,
/// with the ConfigMap and secrets a service of that name would get, applied with kubectl and
/// watched until it succeeds, fails or runs out of time. Helm and OpenShift run jobs through here.
/// </summary>
public sealed partial class KubernetesDeploymentTarget : IJobTarget
{
    /// <summary>How often a running Job is looked at. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The time a run's name is made from. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var cfg = GetConfig(request.Config);
        if (!await KubectlAvailableAsync(ct))
        {
            return JobRunResult.Failed("Run-once jobs on Kubernetes need kubectl on PATH.");
        }

        var svc = await FindServiceAsync(request.Manifest, request.Config, cfg, request.Job, ct);
        var kubectl = Kubectl(cfg);
        var runName = RunName(request.Job, Clock());

        // The job's folder holds this run only: files from an earlier run, or from when it ran as
        // a service (its Deployment), would otherwise be applied with it.
        var dir = Path.Combine(request.OutputDirectory, request.Job);
        Directory.CreateDirectory(dir);
        var files = new List<string>();
        foreach (var (name, model) in KubernetesManifestBuilder.BuildJob(svc, runName, request.Timeout))
        {
            files.Add(await KubernetesManifestGenerator.WriteAsync(dir, name, KubernetesManifestBuilder.ToText(model), ct));
            if (name == KubernetesManifestGenerator.SecretFileName)
            {
                KubernetesManifestGenerator.RestrictToOwner(files[^1]);
            }
        }

        foreach (var stale in Directory.GetFiles(dir, "*.yaml").Except(files, StringComparer.Ordinal))
        {
            File.Delete(stale);
        }

        try
        {
            await EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
            await SyncSecretsAsync(svc, request.Config, kubectl, ct);
            var (ok, output) = await kubectl.ApplyFilesAsync(files.Where(f => f.EndsWith(".yaml", StringComparison.Ordinal)).ToList(), ct);
            if (!ok)
            {
                return JobRunResult.Failed($"kubectl apply failed: {output.Trim()}", runName);
            }

            // When the job used to run as a service, its Deployment would keep running it.
            if (await kubectl.GetJsonAsync("deployment", svc.Namespace, request.Job, ct) is not null)
            {
                await kubectl.DeleteAsync("deployment", svc.Namespace, request.Job, ct);
                request.OnProgress?.Invoke($"removed Deployment {svc.Namespace}/{request.Job} from when it ran as a service");
            }

            // And its Service, Ingress or Route from then: the job's files have none.
            foreach (var obj in await KubernetesPruner.PruneAsync(kubectl, svc, files, cfg, ct))
            {
                request.OnProgress?.Invoke($"removed {obj} from {svc.Namespace}: the job doesn't have it");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message, runName);
        }

        request.OnProgress?.Invoke($"started Job {svc.Namespace}/{runName}");
        var deadline = DateTimeOffset.UtcNow + request.Timeout;
        while (true)
        {
            var json = await kubectl.GetJsonAsync("job", svc.Namespace, runName, ct);
            var status = json is null ? null : KubernetesJobStatus.Parse(json);
            if (status is { Succeeded: true })
            {
                return JobRunResult.Succeeded($"{svc.Namespace}/{runName}");
            }

            if (status is { Failed: true } || json is null || DateTimeOffset.UtcNow >= deadline)
            {
                var logs = await kubectl.GetJobLogsAsync(runName, svc.Namespace, ct: CancellationToken.None);
                var reason = json is null ? "the Job disappeared"
                    : status!.Failed ? status.Reason ?? "the pod failed"
                    : $"still running after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min";
                if (json is not null && !status!.Failed)
                {
                    // Stop it, so it doesn't change the database after the apply gave up on it.
                    try
                    {
                        await kubectl.DeleteAsync("job", svc.Namespace, runName, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning("Could not delete Job {Namespace}/{Name}: {Message}", svc.Namespace, runName, ex.Message);
                    }
                }

                return JobRunResult.Failed(reason, $"{svc.Namespace}/{runName}", logs);
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    /// <summary>
    /// A Job name unique to this run (the template of a Job can't be changed, so every run is a
    /// new Job): <c>{job}-{yyyyMMdd-HHmmss}</c>, kept within the 63 characters of a label value.
    /// </summary>
    internal static string RunName(string job, DateTimeOffset at)
    {
        var suffix = at.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var prefix = job.Length > 47 ? job[..47].TrimEnd('-') : job;
        return $"{prefix}-{suffix}";
    }
}

/// <summary>The parts of a <c>batch/v1</c> Job's status a run needs.</summary>
internal sealed record KubernetesJobStatus(bool Succeeded, bool Failed, string? Reason)
{
    public static KubernetesJobStatus Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
        {
            return new(false, false, null);
        }

        var succeeded = Count(status, "succeeded") > 0;
        var failed = Count(status, "failed") > 0;
        string? reason = null;
        if (status.TryGetProperty("conditions", out var conditions) && conditions.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in conditions.EnumerateArray())
            {
                var type = Str(c, "type");
                if (Str(c, "status") != "True")
                {
                    continue;
                }

                if (type is "Complete" or "SuccessCriteriaMet")
                {
                    succeeded = true;
                }
                else if (type is "Failed" or "FailureTarget")
                {
                    failed = true;
                    reason = string.Join(": ", new[] { Str(c, "reason"), Str(c, "message") }.Where(s => !string.IsNullOrEmpty(s)));
                }
            }
        }

        return new(succeeded && !failed, failed, string.IsNullOrEmpty(reason) ? null : reason);
    }

    private static int Count(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
