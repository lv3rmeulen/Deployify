using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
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
            var (ok, output) = await kubectl.ApplyFilesAsync(
                files.Where(f => f.EndsWith(".yaml", StringComparison.Ordinal)).ToList(), ct, KubernetesOwnedSecret.InlineStep(svc, kubectl));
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
        var watch = new JobRunWatch(request);
        var lookedAgain = false;
        while (true)
        {
            var run = await watch.LookAsync(() => LookAsync(kubectl, svc.Namespace, runName, svc.ServiceName, ct), ct);
            if (run is { Status.Succeeded: true })
            {
                return JobRunResult.Succeeded($"{svc.Namespace}/{runName}");
            }

            // A sidecar (Dapr, or a service mesh's proxy the cluster injects) keeps running after the job's
            // own container exits, and with it the pod and the Job, until the deadline. So the job's
            // container decides: once it has exited, its exit code is the result, and the Job is stopped.
            if (run is { Exit: { } exit })
            {
                var logs = exit.Code == 0 ? null : await kubectl.GetJobLogsAsync(runName, svc.Namespace, ct: CancellationToken.None);
                await StopJobAsync(kubectl, svc.Namespace, runName);
                return exit.Code == 0
                    ? JobRunResult.Succeeded($"{svc.Namespace}/{runName}")
                    : JobRunResult.Failed($"exited with code {exit.Code.ToString(CultureInfo.InvariantCulture)}" +
                                          (exit.Reason is { } r ? $" ({r})" : ""), $"{svc.Namespace}/{runName}", logs);
            }

            // The run may have ended since that look, while the deadline passed: look again before deleting
            // the Job, which takes the run's outcome with it.
            if (run is not { Status.Failed: true } && !watch.Lost && DateTimeOffset.UtcNow >= deadline && !lookedAgain)
            {
                lookedAgain = true;
                continue;
            }

            if (run is { Status.Failed: true } || watch.Lost || DateTimeOffset.UtcNow >= deadline)
            {
                // Read before the Job is deleted, which takes its pod and its output with it.
                var logs = await kubectl.GetJobLogsAsync(runName, svc.Namespace, ct: CancellationToken.None);
                var reason = run is { Status: { Failed: true } failed }
                    ? failed.Reason ?? "the pod failed"
                    : await watch.GiveUpAsync("the Job disappeared", "still running",
                        () => kubectl.DeleteAsync("job", svc.Namespace, runName, CancellationToken.None));
                return JobRunResult.Failed(reason, $"{svc.Namespace}/{runName}", logs);
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    /// <summary>The run's Job and, while that hasn't ended, how the job's own container did; null when there is no such Job.</summary>
    private static async Task<KubernetesJobLook?> LookAsync(
        KubectlRunner kubectl, string ns, string runName, string container, CancellationToken ct)
    {
        if (await kubectl.GetJsonAsync("job", ns, runName, ct) is not { } json)
        {
            return null;
        }

        var status = KubernetesJobStatus.Parse(json);
        return new KubernetesJobLook(status, status.Succeeded || status.Failed
            ? null
            : KubernetesJobPods.Exit(await kubectl.GetJobPodsJsonAsync(runName, ns, ct), container));
    }

    /// <summary>Deletes a run's Job, and with it its pod and any sidecar still running there.</summary>
    private async Task StopJobAsync(KubectlRunner kubectl, string ns, string runName)
    {
        try
        {
            await kubectl.DeleteAsync("job", ns, runName, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not delete Job {Namespace}/{Name}: {Message}", ns, runName, ex.Message);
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

/// <summary>One look at a run: its Job, and how the job's own container ended if only that has.</summary>
internal sealed record KubernetesJobLook(KubernetesJobStatus Status, KubernetesJobExit? Exit);

/// <summary>How a job's own container ended.</summary>
internal sealed record KubernetesJobExit(int Code, string? Reason);

/// <summary>The parts of a Job run's pods (<c>kubectl get pods -o json</c>) a run needs.</summary>
internal static class KubernetesJobPods
{
    /// <summary>
    /// How <paramref name="container"/> ended in a pod of the run, or null while it hasn't (or there is no
    /// pod yet). Only that container counts: a sidecar next to it can still be running.
    /// </summary>
    public static KubernetesJobExit? Exit(string podsJson, string container)
    {
        if (string.IsNullOrWhiteSpace(podsJson))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(podsJson);
        if (!doc.RootElement.TryGetProperty("items", out var pods) || pods.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var pod in pods.EnumerateArray())
        {
            if (!pod.TryGetProperty("status", out var status) ||
                !status.TryGetProperty("containerStatuses", out var statuses) || statuses.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var s in statuses.EnumerateArray())
            {
                if (s.TryGetProperty("name", out var name) && name.GetString() == container &&
                    s.TryGetProperty("state", out var state) && state.TryGetProperty("terminated", out var terminated) &&
                    terminated.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number)
                {
                    var reason = terminated.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String &&
                                 r.GetString() is { Length: > 0 } text && text != "Completed" && text != "Error"
                        ? text
                        : null;
                    return new KubernetesJobExit(code.GetInt32(), reason);
                }
            }
        }

        return null;
    }
}
