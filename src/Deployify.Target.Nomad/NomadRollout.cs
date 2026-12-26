using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// Health-gated rollout for Nomad jobs, shared by the Nomad and Nomad+Consul targets.
/// A revision is a job version ("3"). Restoring reverts the job, which registers the old spec
/// as a new version, so <see cref="RestoreAsync"/> reports the version to wait for.
/// </summary>
public sealed partial class NomadRollout(ILogger logger)
{
    /// <summary>
    /// Job secrets (Nomad Variables) as they were before the rollout, held in memory for a rollback
    /// in the same run. For later rollbacks a copy is also kept in Nomad itself, under
    /// <see cref="BackupRoot"/>, and the journal records only its path.
    /// </summary>
    private readonly ConcurrentDictionary<string, Dictionary<string, string>?> _variablesBefore = new();

    /// <summary>Where copies of job secrets are kept for rollbacks: <c>deployify/rollback/{job}/v{version}</c>.</summary>
    public const string BackupRoot = "deployify/rollback";

    /// <summary>Backups kept per job; older ones are deleted when a new one is written.</summary>
    public const int BackupsKept = 5;

    private const string SecretsBackupKey = "secretsBackup";
    private const string SecretsBeforeKey = "secretsBefore";

    public async Task<ServiceSnapshot> CaptureAsync(NomadClient client, string @namespace, string job, CancellationToken ct)
    {
        var info = await client.GetJobAsync(job, ct);

        var key = VariableKey(@namespace, job);
        var data = new Dictionary<string, string>();
        try
        {
            var before = await client.GetVariableItemsAsync(NomadVariables.JobPath(job), ct);
            _variablesBefore[key] = before;
            if (before is null)
            {
                data[SecretsBeforeKey] = "none";
            }
            else if (await BackUpAsync(client, job, info, before, ct) is { } backupPath)
            {
                data[SecretsBackupKey] = backupPath;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _variablesBefore.TryRemove(key, out _);
            logger.LogWarning("Could not read the secrets of {Job} ({Message}); a rollback will not restore them.",
                job, ex.Message);
        }

        // A run-once job's last run isn't a version of the service to go back to; applying purges it.
        return info is null || info.Stop || info.IsBatch
            ? new ServiceSnapshot { ServiceName = job, Existed = false, Data = data }
            : new ServiceSnapshot
            {
                ServiceName = job,
                Existed = true,
                Revision = info.Version.ToString(CultureInfo.InvariantCulture),
                Data = data
            };
    }

    /// <summary>
    /// Copies the job's secrets to <c>deployify/rollback/{job}/v{version}</c>, a path the job's
    /// own tasks can't read, and deletes all but the newest <see cref="BackupsKept"/> copies.
    /// Returns the path, or null when the copy couldn't be written (the rollback then only works
    /// in the same run).
    /// </summary>
    private async Task<string?> BackUpAsync(
        NomadClient client, string job, NomadJobInfo? info, Dictionary<string, string> items, CancellationToken ct)
    {
        var prefix = $"{BackupRoot}/{job}/";
        var path = prefix + (info is null ? "new" : $"v{info.Version.ToString(CultureInfo.InvariantCulture)}");
        try
        {
            await client.PutVariableAsync(path, items, ct);

            var backups = await client.ListVariablePathsAsync(prefix, ct);
            foreach (var old in backups
                         .Select(p => (Path: p, Version: long.TryParse(p[prefix.Length..].TrimStart('v'),
                             NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1))
                         .OrderByDescending(b => b.Version)
                         .Skip(BackupsKept))
            {
                await client.DeleteVariableAsync(old.Path, ct);
            }

            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not keep a copy of the secrets of {Job} in Nomad ({Message}); only a rollback " +
                              "in this run will restore them.", job, ex.Message);
            return null;
        }
    }

    /// <summary>The version Nomad registered for the job just submitted.</summary>
    public static async Task<string> CurrentVersionAsync(NomadClient client, string job, CancellationToken ct)
    {
        var info = await client.GetJobAsync(job, ct)
                   ?? throw new InvalidOperationException($"Job '{job}' was submitted but Nomad doesn't list it.");
        return info.Version.ToString(CultureInfo.InvariantCulture);
    }

    public static async Task<HealthObservation> ObserveAsync(
        NomadClient client, string job, string revision, bool autoRevert, CancellationToken ct)
    {
        var info = await client.GetJobAsync(job, ct);
        var deployments = await client.GetDeploymentsAsync(job, ct);
        return Evaluate(info, deployments, ParseVersion(revision), autoRevert);
    }

    public async Task<string?> RestoreAsync(
        NomadClient client, string @namespace, ServiceSnapshot snapshot, CancellationToken ct)
    {
        var job = snapshot.ServiceName;
        var deployments = await client.GetDeploymentsAsync(job, ct);

        // Nomad may already be going back to that version itself (auto_revert). Its rollback is left to
        // finish: failing it would leave the job as it is, because reverting to the spec the job already
        // has registers no new version, and Nomad replaces nothing more for a failed one.
        if (snapshot is { Existed: true, Revision: { } wanted } &&
            await client.GetJobAsync(job, ct) is { Stop: false } current &&
            AutoRevertedTo(deployments, current.Version) == ParseVersion(wanted))
        {
            await RestoreVariablesAsync(client, @namespace, snapshot, ct);
            logger.LogInformation("Nomad already reverted {Job} to version {Previous} (now version {Reverted}).",
                job, wanted, current.Version);
            PromoteWhenHealthy(@namespace, job, current.Version);
            return current.Version.ToString(CultureInfo.InvariantCulture);
        }

        // Canaries waiting for promotion are stopped first, so they take no more traffic.
        foreach (var waiting in deployments.Where(d => d.AwaitingPromotion && d.Id is not null))
        {
            await client.FailDeploymentAsync(waiting.Id!, ct);
            logger.LogInformation("Stopped the canaries of {Job} (version {Version}).", job, waiting.JobVersion);
        }

        // Secrets first, so the reverted allocations find the revision they read.
        await RestoreVariablesAsync(client, @namespace, snapshot, ct);

        var info = await client.GetJobAsync(job, ct);
        if (snapshot is not { Existed: true, Revision: { } revision })
        {
            // A run-once job that apply didn't replace, because it still runs, is left to end.
            if (info is { Stop: false, IsBatch: false })
            {
                await client.StopJobAsync(job, purge: false, ct);
                logger.LogInformation("Stopped new job {Job}.", job);
            }

            return null;
        }

        var previous = ParseVersion(revision);
        if (info is null)
        {
            throw new InvalidOperationException($"Job '{job}' no longer exists in Nomad, so it can't be reverted.");
        }

        if (info.Version == previous && !info.Stop)
        {
            return revision; // the rollout never changed the job
        }

        await client.RevertJobAsync(job, previous, ct);
        var reverted = await CurrentVersionAsync(client, job, ct);
        logger.LogInformation("Reverted {Job} to version {Previous} (now version {Reverted}).", job, previous, reverted);

        // A job that uses canaries rolls its revert out as canaries too; the old version is known
        // good, so it is promoted as soon as its canaries are healthy (see ObserveAsync).
        PromoteWhenHealthy(@namespace, job, ParseVersion(reverted));
        return reverted;
    }

    /// <summary>Restored versions to promote once their canaries are healthy, keyed by namespace/job.</summary>
    private readonly ConcurrentDictionary<string, long> _promoteWhenHealthy = new();

    private void PromoteWhenHealthy(string @namespace, string job, long version)
        => _promoteWhenHealthy[$"{@namespace}/{job}"] = version;

    /// <summary>
    /// The version that job version <paramref name="version"/> goes back to, when Nomad's auto_revert
    /// registered it; null when someone submitted it. Nomad registers it as it fails the deployment of the
    /// version before, and says so there.
    /// </summary>
    private static long? AutoRevertedTo(IReadOnlyList<NomadDeploymentInfo> deployments, long version)
        => deployments.FirstOrDefault(d => d.JobVersion == version - 1 && d.Status == "failed") is { StatusDescription: { } why } &&
           AutoRevertRegex().Match(why) is { Success: true } match
            ? ParseVersion(match.Groups["to"].Value)
            : null;

    [GeneratedRegex(" - rolling back to job version (?<to>[0-9]+)$")]
    private static partial Regex AutoRevertRegex();

    /// <summary>
    /// <see cref="ObserveAsync(NomadClient, string, string, bool, CancellationToken)"/>, and for a
    /// version this rollout, or Nomad's auto_revert, restored whose canaries wait for promotion: promotes
    /// it once they are healthy.
    /// </summary>
    public async Task<HealthObservation> ObserveAsync(
        NomadClient client, string @namespace, string job, string revision, bool autoRevert, CancellationToken ct)
    {
        var key = $"{@namespace}/{job}";
        if (_promoteWhenHealthy.TryGetValue(key, out var restored) && restored == ParseVersion(revision))
        {
            var ours = (await client.GetDeploymentsAsync(job, ct)).FirstOrDefault(d => d.JobVersion == restored);
            if (ours is { AwaitingPromotion: true, Id: { } id } && ours.HealthyAllocs >= ours.DesiredCanaries)
            {
                await client.PromoteDeploymentAsync(id, ct);
                _promoteWhenHealthy.TryRemove(key, out _);
                logger.LogInformation("Promoted restored version {Version} of {Job}.", restored, job);
                return HealthObservation.Progressing("promoted the restored version");
            }
        }

        var observation = await ObserveAsync(client, job, revision, autoRevert, ct);
        if (observation is { State: HealthState.RevertedByPlatform, Revision: { } reverted } &&
            AutoRevertedTo(await client.GetDeploymentsAsync(job, ct), ParseVersion(reverted)) is not null)
        {
            // Nomad doesn't promote its own rollback when the version it went back to uses canaries.
            PromoteWhenHealthy(@namespace, job, ParseVersion(reverted));
        }

        return observation;
    }

    // ── Canary and blue-green ─────────────────────────────────────────────────

    /// <summary>
    /// The canaries of job version <paramref name="revision"/>: healthy once all of them are,
    /// while they wait for promotion.
    /// </summary>
    public static async Task<HealthObservation> ObserveCanariesAsync(
        NomadClient client, string job, string revision, bool autoRevert, CancellationToken ct)
    {
        var info = await client.GetJobAsync(job, ct);
        var deployments = await client.GetDeploymentsAsync(job, ct);
        return EvaluateCanaries(info, deployments, ParseVersion(revision), autoRevert);
    }

    public static HealthObservation EvaluateCanaries(
        NomadJobInfo? job, IReadOnlyList<NomadDeploymentInfo> deployments, long version, bool autoRevert)
    {
        var ours = deployments.FirstOrDefault(d => d.JobVersion == version);
        if (ours is null || ours.DesiredCanaries == 0 || ours.Status != "running")
        {
            // Not a canary deployment (anymore): judged like any other.
            return Evaluate(job, deployments, version, autoRevert);
        }

        var detail = $"{Math.Min(ours.HealthyAllocs, ours.DesiredCanaries)}/{ours.DesiredCanaries} canary allocation(s) healthy" +
                     (ours.UnhealthyAllocs > 0 ? $", {ours.UnhealthyAllocs} unhealthy" : "");
        if (ours.UnhealthyAllocs > 0)
        {
            return HealthObservation.Failed(detail);
        }

        return ours.HealthyAllocs >= ours.DesiredCanaries
            ? HealthObservation.Healthy(detail)
            : HealthObservation.Progressing(detail);
    }

    /// <summary>The share of the job's allocations that are canaries of <paramref name="revision"/>, in percent.</summary>
    public static async Task<int> CanaryShareAsync(NomadClient client, string job, string revision, CancellationToken ct)
    {
        var ours = (await client.GetDeploymentsAsync(job, ct)).FirstOrDefault(d => d.JobVersion == ParseVersion(revision))
                   ?? throw new InvalidOperationException($"Nomad has no deployment of version {revision} of {job}.");
        var total = ours.DesiredTotal + ours.DesiredCanaries;
        return total == 0 ? 0 : (int)Math.Round(100.0 * ours.DesiredCanaries / total, MidpointRounding.AwayFromZero);
    }

    /// <summary>Promotes the canaries of <paramref name="revision"/>; Nomad then replaces the old allocations.</summary>
    public async Task PromoteAsync(NomadClient client, string job, string revision, CancellationToken ct)
    {
        var ours = (await client.GetDeploymentsAsync(job, ct)).FirstOrDefault(d => d.JobVersion == ParseVersion(revision));
        if (ours is not { AwaitingPromotion: true, Id: { } id })
        {
            return; // already promoted, or Nomad placed no canaries
        }

        await client.PromoteDeploymentAsync(id, ct);
        logger.LogInformation("Promoted the canaries of {Job} (version {Version}).", job, revision);
    }

    private async Task RestoreVariablesAsync(
        NomadClient client, string @namespace, ServiceSnapshot snapshot, CancellationToken ct)
    {
        var job = snapshot.ServiceName;
        Dictionary<string, string>? before;
        if (_variablesBefore.TryGetValue(VariableKey(@namespace, job), out var inMemory))
        {
            before = inMemory;
        }
        else if (snapshot.Data.TryGetValue(SecretsBeforeKey, out var marker) && marker == "none")
        {
            before = null;
        }
        else if (snapshot.Data.TryGetValue(SecretsBackupKey, out var backupPath))
        {
            // A rollback from a later process: read the copy kept in Nomad.
            before = await client.GetVariableItemsAsync(backupPath, ct)
                     ?? throw new InvalidOperationException(
                         $"The copy of {job}'s secrets at {backupPath} is gone, so they can't be restored.");
        }
        else
        {
            return; // never captured
        }

        var path = NomadVariables.JobPath(job);
        var now = await client.GetVariableItemsAsync(path, ct);
        if (before is null)
        {
            if (now is not null)
            {
                await client.DeleteVariableAsync(path, ct);
                logger.LogInformation("Removed the secrets of {Job}, which had none before.", job);
            }

            return;
        }

        // The old items go back over the current ones. Items added since (the rollout's own
        // revision, see NomadSecretRevisions) stay until a later apply drops them: allocations
        // still running the rolled-out version read them, and removing them would restart those
        // allocations with empty secrets while the revert replaces them.
        var restored = now is null ? new Dictionary<string, string>() : new Dictionary<string, string>(now);
        foreach (var (key, value) in before)
        {
            restored[key] = value;
        }

        if (SameItems(restored, now))
        {
            return; // unchanged: rewriting would restart the tasks for nothing
        }

        await client.PutVariableAsync(path, restored, ct);

        logger.LogInformation("Restored the secrets of {Job}.", job);
    }

    /// <summary>Turns a job and its deployments into a health observation for one job version.</summary>
    public static HealthObservation Evaluate(
        NomadJobInfo? job, IReadOnlyList<NomadDeploymentInfo> deployments, long version, bool autoRevert)
    {
        if (job is null)
        {
            return HealthObservation.Failed("the Nomad job is not registered");
        }

        if (job.Stop)
        {
            return HealthObservation.Failed("the Nomad job was stopped");
        }

        var ours = deployments.FirstOrDefault(d => d.JobVersion == version);
        var newer = deployments.Where(d => d.JobVersion > version).OrderByDescending(d => d.JobVersion).FirstOrDefault();

        if (ours is null)
        {
            if (newer is not null)
            {
                return HealthObservation.Failed($"version {newer.JobVersion} replaced version {version}");
            }

            if (job.Version == version && job.Count == 0)
            {
                return HealthObservation.Healthy("count is 0, nothing to run");
            }

            // A job without an update block (or one Nomad didn't need to redeploy) has no deployment.
            if (deployments.Count == 0 && job.Version == version && job.Status == "running")
            {
                return HealthObservation.Healthy("running (no deployment to watch)");
            }

            return HealthObservation.Progressing($"waiting for Nomad to start deploying version {version}");
        }

        var counts = $"{ours.HealthyAllocs}/{ours.DesiredTotal} allocation(s) healthy" +
                     (ours.UnhealthyAllocs > 0 ? $", {ours.UnhealthyAllocs} unhealthy" : "");
        var why = string.IsNullOrWhiteSpace(ours.StatusDescription) ? null : ours.StatusDescription;

        switch (ours.Status)
        {
            case "successful":
                return HealthObservation.Healthy(counts);
            case "failed":
                if (autoRevert && newer is not null)
                {
                    return HealthObservation.Reverted(
                        $"Nomad rolled back to an earlier version (now version {newer.JobVersion}): {why ?? "deployment failed"}",
                        newer.JobVersion.ToString(CultureInfo.InvariantCulture));
                }

                if (autoRevert && job.Version > version && job.Count == 0 && AutoRevertedTo(deployments, job.Version) is not null)
                {
                    // Back to a count of 0, for which Nomad creates no deployment.
                    return HealthObservation.Reverted(
                        $"Nomad rolled back to a version with a count of 0 (now version {job.Version}): {why}",
                        job.Version.ToString(CultureInfo.InvariantCulture));
                }

                // Nomad also says when it is "not rolling back": the failed version is the one it would go back to.
                if (autoRevert && why is not null && AutoRevertRegex().IsMatch(why))
                {
                    return HealthObservation.Progressing($"Nomad is rolling back: {why}");
                }

                return HealthObservation.Failed(why ?? "the Nomad deployment failed");
            case "cancelled":
                return HealthObservation.Failed(newer is not null
                    ? $"cancelled: version {newer.JobVersion} was submitted"
                    : why ?? "the Nomad deployment was cancelled");
            default:
                return HealthObservation.Progressing(counts);
        }
    }

    public static long ParseVersion(string revision)
        => long.TryParse(revision, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw new FormatException($"'{revision}' is not a Nomad job version.");

    private static string VariableKey(string @namespace, string job) => $"{@namespace}/{job}";

    private static bool SameItems(Dictionary<string, string>? a, Dictionary<string, string>? b)
        => a is null || b is null
            ? a is null && b is null
            : a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
