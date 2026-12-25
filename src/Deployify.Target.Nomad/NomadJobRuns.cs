using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// Run-once jobs on Nomad, for the Nomad and Nomad + Consul targets: the job file a service of
/// that name would get, registered as a <c>batch</c> job under the same ID (so its tasks still
/// read their secrets from <c>nomad/jobs/{job}</c>), with no restarts, no rescheduling and no
/// health checks. A run-ID in the job meta makes every apply a new version, which Nomad runs.
/// </summary>
public static class NomadJobRuns
{
    /// <summary>Meta key on a run-once job: the job's name.</summary>
    public const string JobMetaKey = "deployify-job";

    /// <summary>Meta key on a run-once job: this run, so each apply registers a new version.</summary>
    public const string RunMetaKey = "deployify-run";

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Turns the service job in <paramref name="job"/> into a batch job for one run. Without
    /// Deployify's managed meta key, so plan, prune and destroy leave it to Nomad's garbage collector.
    /// </summary>
    public static JsonObject ToBatch(JsonObject job, string name, string runId)
    {
        job["Type"] = "batch";
        job.Remove("Update");
        var meta = job["Meta"] as JsonObject ?? new JsonObject();
        meta.Remove(NomadClient.ManagedMetaKey);
        meta[JobMetaKey] = name;
        meta[RunMetaKey] = runId;
        job["Meta"] = meta;

        foreach (var group in (job["TaskGroups"] as JsonArray ?? []).OfType<JsonObject>())
        {
            group["Count"] = 1;
            group.Remove("Update");
            group["RestartPolicy"] = new JsonObject { ["Attempts"] = 0, ["Mode"] = "fail" };
            group["ReschedulePolicy"] = new JsonObject { ["Attempts"] = 0, ["Unlimited"] = false };

            // A run-once task isn't a service anyone checks; its Consul Connect sidecar stays, so
            // it can reach its upstreams, and Nomad stops the sidecar when the task exits.
            foreach (var service in (group["Services"] as JsonArray ?? []).OfType<JsonObject>())
            {
                service.Remove("Checks");
                service.Remove("CanaryTags");
            }
        }

        return job;
    }

    /// <summary>
    /// Registers the job file at <paramref name="jobPath"/> as a batch run and waits for its
    /// allocation to complete or fail. Once it has, the run's secrets are deleted from Nomad:
    /// nothing reads them after the task has started, and the batch job, which Nomad's garbage
    /// collector removes in time, isn't one plan, prune or destroy would ever clean up.
    /// </summary>
    public static async Task<JobRunResult> RunAsync(
        NomadClient client, string jobPath, string name, IReadOnlyDictionary<string, string> secrets,
        JobRunRequest request, DateTimeOffset now, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var result = await RunToEndAsync(client, jobPath, name, secrets, request, now, delay, ct);
        await DeleteSecretsAsync(client, name, request, ct);
        return result;
    }

    /// <summary>
    /// Purges the last run of <paramref name="name"/>, so it can be registered as a service: Nomad won't
    /// change a job's type. Does nothing when there is none. Throws while the run hasn't ended, because
    /// purging it would stop it halfway, and for a job that isn't this environment's.
    /// </summary>
    public static async Task RemoveEndedRunAsync(NomadClient client, string name, ILogger logger, CancellationToken ct)
    {
        if (await client.GetJobAsync(name, ct) is not { IsBatch: true } run)
        {
            return;
        }

        await client.EnsureNotForeignAsync(name, ct);
        if (run.Status == "running")
        {
            throw new InvalidOperationException(
                $"Job '{name}' is still running as a run-once job, so it can't be deployed as a service yet. " +
                $"Wait until it has ended, or stop it with 'nomad job stop {name}', and apply again.");
        }

        await client.StopJobAsync(name, purge: true, ct);
        logger.LogInformation("Removed the batch job {Job} from when it was a run-once job.", name);
    }

    /// <summary>
    /// A new ID for each run: the time, to read, and a random part, so two runs in the same second
    /// still differ. A run that registered the same job again would make no new version, and the
    /// last run's allocation would be taken for this one's.
    /// </summary>
    public static string NewRunId(DateTimeOffset now)
        => $"{now.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}";

    private static async Task DeleteSecretsAsync(NomadClient client, string name, JobRunRequest request, CancellationToken ct)
    {
        var path = NomadVariables.JobPath(name);
        try
        {
            if (await client.GetVariableItemsAsync(path, ct) is not null)
            {
                await client.DeleteVariableAsync(path, ct);
                request.OnProgress?.Invoke($"deleted the run's secrets ({path})");
            }

            // The registry password (registryAuth Secret) is kept under the job's own path.
            foreach (var registry in await client.ListVariablePathsAsync($"{path}/", ct))
            {
                await client.DeleteVariableAsync(registry, ct);
                request.OnProgress?.Invoke($"deleted the run's registry password ({registry})");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            request.OnProgress?.Invoke($"could not delete the run's secrets ({path}): {ex.Message}; delete the variable by hand");
        }
    }

    private static async Task<JobRunResult> RunToEndAsync(
        NomadClient client, string jobPath, string name, IReadOnlyDictionary<string, string> secrets,
        JobRunRequest request, DateTimeOffset now, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var runId = NewRunId(now);
        string? mainTask;
        try
        {
            if (await client.GetJobJsonAsync(name, ct) is { } existing)
            {
                // Another team's or environment's job of the same name is neither purged nor replaced.
                client.EnsureNotForeign(name, existing);

                // Nomad won't change a job's type: a job that ran as a service is purged first.
                if (TypeOf(existing) is { } type && type != "batch")
                {
                    await client.StopJobAsync(name, purge: true, ct);
                    request.OnProgress?.Invoke($"removed the {type} job {name} from when it ran as a service");
                }
            }

            // The run reads its own revision of the secrets (see NomadSecretRevisions).
            var revision = secrets.Count > 0 ? await NomadSecretRevisions.StageAsync(client, name, secrets, ct) : null;
            var (_, job) = await client.ReadJobFileAsync(jobPath, revision, ct);
            mainTask = MainTask(job);

            await client.SubmitJobAsync(ToBatch(job, name, runId), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // a request that timed out is an OperationCanceledException too
        {
            return JobRunResult.Failed(ex.Message, name);
        }

        // The run goes on in Nomad from here, whether or not a request to Nomad fails: a failed look at
        // it is tried again until the run's time is up.
        var deadline = DateTimeOffset.UtcNow + request.Timeout;
        var runName = name;
        long? version = null;
        NomadAllocationStatus? allocation = null;
        string? unanswered = null;
        while (true)
        {
            try
            {
                if (version is null)
                {
                    version = (await client.GetJobAsync(name, ct))?.Version
                              ?? throw new InvalidOperationException($"job '{name}' was submitted but Nomad doesn't list it");
                    runName = $"{name} v{version.Value.ToString(CultureInfo.InvariantCulture)}";
                    request.OnProgress?.Invoke($"registered batch job {runName}");
                }

                var latest = Latest(await client.GetJobAllocationsJsonAsync(name, ct), version.Value);
                if (latest is { } a && a.Id != allocation?.Id)
                {
                    request.OnProgress?.Invoke($"allocation {a.Id[..Math.Min(8, a.Id.Length)]} placed");
                }

                allocation = latest;
                unanswered = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (unanswered is null)
                {
                    request.OnProgress?.Invoke($"could not read the run's state, trying again: {ex.Message}");
                }

                unanswered = ex.Message;
            }

            switch (allocation?.ClientStatus)
            {
                case "complete":
                    return JobRunResult.Succeeded(runName);
                case "failed" or "lost":
                    return JobRunResult.Failed(allocation.Value.Reason ?? $"the allocation {allocation.Value.ClientStatus}",
                        runName, await LogsAsync(client, allocation.Value.Id, mainTask ?? name));
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                var logs = allocation is { } running ? await LogsAsync(client, running.Id, mainTask ?? name) : null;
                var reason = unanswered is not null
                    ? $"Nomad gave no answer about the run when its {Minutes(request.Timeout)} were up, so how it ended is unknown ({unanswered})"
                    : allocation is null
                        ? $"no allocation was placed within {Minutes(request.Timeout)} (check the job's evaluation in Nomad)"
                        : $"still running after {Minutes(request.Timeout)}";
                try
                {
                    await client.StopJobAsync(name, purge: false, CancellationToken.None);
                    reason += "; the job was stopped";
                }
                catch (Exception ex)
                {
                    reason += $"; the job could not be stopped and may still run ({ex.Message}): stop it with 'nomad job stop {name}'";
                }

                return JobRunResult.Failed(reason, runName, logs);
            }

            await delay(PollInterval, ct);
        }
    }
    private static string Minutes(TimeSpan t) => $"{t.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min";

    /// <summary>The newest allocation of <paramref name="version"/>, from GET /v1/job/:id/allocations.</summary>
    public static NomadAllocationStatus? Latest(string json, long version)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        NomadAllocationStatus? latest = null;
        long latestIndex = -1;
        foreach (var a in doc.RootElement.EnumerateArray())
        {
            if (!a.TryGetProperty("JobVersion", out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt64() != version)
            {
                continue;
            }

            var index = a.TryGetProperty("CreateIndex", out var ci) && ci.ValueKind == JsonValueKind.Number ? ci.GetInt64() : 0;
            if (index < latestIndex)
            {
                continue;
            }

            latestIndex = index;
            latest = new NomadAllocationStatus(
                Str(a, "ID") ?? "",
                Str(a, "ClientStatus") ?? "pending",
                FailureReason(a));
        }

        return latest;
    }

    /// <summary>The last event of a failed task: "Terminated: Exit Code: 1", "Driver Failure: …".</summary>
    private static string? FailureReason(JsonElement allocation)
    {
        if (!allocation.TryGetProperty("TaskStates", out var states) || states.ValueKind != JsonValueKind.Object)
        {
            return Str(allocation, "ClientDescription");
        }

        foreach (var task in states.EnumerateObject())
        {
            if (!task.Value.TryGetProperty("Failed", out var failed) || failed.ValueKind != JsonValueKind.True ||
                !task.Value.TryGetProperty("Events", out var events) || events.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var interesting = events.EnumerateArray()
                .Where(e => Str(e, "Type") is "Terminated" or "Driver Failure" or "Failed Validation" or "Setup Failure" or "Killed")
                .LastOrDefault();
            if (interesting.ValueKind == JsonValueKind.Object)
            {
                var message = Str(interesting, "DisplayMessage");
                return $"{task.Name}: {Str(interesting, "Type")}" + (string.IsNullOrEmpty(message) ? "" : $": {message}");
            }
        }

        return Str(allocation, "ClientDescription");
    }

    private static async Task<string?> LogsAsync(NomadClient client, string allocId, string task)
    {
        try
        {
            var text = new StringBuilder();
            foreach (var stderr in new[] { false, true })
            {
                await foreach (var line in client.StreamTaskLogLinesAsync(allocId, task, stderr, follow: false, bytesFromEnd: 8000,
                                   CancellationToken.None))
                {
                    text.AppendLine(line);
                }
            }

            return text.Length == 0 ? null : text.ToString();
        }
        catch (Exception)
        {
            return null; // The allocation's files may already be gone.
        }
    }

    /// <summary>The task that isn't a sidecar or hook: the job itself.</summary>
    private static string? MainTask(JsonObject job)
        => (job["TaskGroups"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(g => (g["Tasks"] as JsonArray ?? []).OfType<JsonObject>())
            .FirstOrDefault(t => t["Lifecycle"] is null)?["Name"]?.GetValue<string>();

    private static string? TypeOf(string jobJson)
    {
        using var doc = JsonDocument.Parse(jobJson);
        return Str(doc.RootElement, "Type");
    }

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>One allocation of a run-once job: pending, running, complete, failed or lost.</summary>
public readonly record struct NomadAllocationStatus(string Id, string ClientStatus, string? Reason);
