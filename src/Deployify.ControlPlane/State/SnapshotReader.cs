using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.Core.Drift;
using Deployify.Core.Models;
using Deployify.Core.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.State;

/// <summary>
/// Reads each environment's deployment state the way the CLI writes it: the lock, the deployed
/// baseline, the release history and the last drift result. Never writes.
/// </summary>
public sealed class SnapshotReader(
    EnvironmentCatalog catalog,
    DriftReports driftReports,
    IOptions<ControlPlaneOptions> options,
    TimeProvider time,
    ILogger<SnapshotReader> logger)
{
    /// <summary>Release records never change once written, so each is read once.</summary>
    private readonly ConcurrentDictionary<string, ReleaseRecord> _releases = new(StringComparer.Ordinal);

    public async Task<ControlPlaneSnapshot> ReadAsync(CancellationToken ct = default)
    {
        IReadOnlyList<CatalogEnvironment> environments;
        try
        {
            environments = await catalog.GetAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the environments");
            return new ControlPlaneSnapshot { At = time.GetUtcNow(), Error = ex.Message };
        }

        var views = await Task.WhenAll(environments.Select(e => ReadEnvironmentAsync(e, ct)));
        return new ControlPlaneSnapshot
        {
            At = time.GetUtcNow(),
            Environments = views,
            DriftCheckedAt = driftReports.LastRun
        };
    }

    /// <summary>The newest <paramref name="limit"/> release records of <paramref name="environment"/>, newest first.</summary>
    public async Task<IReadOnlyList<ReleaseRecord>> ReleasesAsync(CatalogEnvironment environment, int limit, CancellationToken ct = default)
    {
        await using var state = catalog.Open(environment);
        return await ReleasesAsync(state, limit, ct);
    }

    private async Task<IReadOnlyList<ReleaseRecord>> ReleasesAsync(StateSession state, int limit, CancellationToken ct)
    {
        var prefix = ReleaseLog.Prefix(state);
        var keys = (await state.Backend.ListAsync(prefix, ct))
            .Where(k => k.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

        var records = new List<ReleaseRecord>();
        for (var i = keys.Count - 1; i >= 0 && records.Count < limit; i--)
        {
            var cacheKey = state.Backend.Description + "|" + keys[i];
            if (_releases.TryGetValue(cacheKey, out var cached))
            {
                records.Add(cached);
                continue;
            }

            // Pruned between the listing and the read: skip it.
            if (await state.Backend.ReadAsync(keys[i], ct) is not { } blob)
            {
                continue;
            }

            try
            {
                var record = ReleaseLog.Read(blob.Data, $"Release record '{keys[i]}' in {state.Backend.Description}");
                _releases[cacheKey] = record;
                records.Add(record);
            }
            catch (StateFormatException ex)
            {
                logger.LogWarning("Skipping a release record: {Message}", ex.Message);
            }
        }

        return records;
    }

    private async Task<EnvironmentView> ReadEnvironmentAsync(CatalogEnvironment environment, CancellationToken ct)
    {
        var view = new EnvironmentView
        {
            Name = environment.Name,
            Target = environment.Target,
            Order = environment.Order,
            PromoteFrom = environment.Policy.PromoteFrom,
            RequiredApprovals = environment.Policy.RequiredApprovals
        };

        try
        {
            await using var state = catalog.Open(environment);
            view = view with { Backend = state.Backend.Description };

            var now = time.GetUtcNow();
            var lockTask = StateLease.PeekAsync(state.Backend, state.LockKey, time, ct);
            var deployedTask = DeployedBaselineStore.ReadAsync(state, ct);
            var driftTask = DriftStatusStore.ReadAsync(state, ct);
            var releases = await ReleasesAsync(state, Math.Max(1, options.Value.HistoryLimit), ct);

            return view with
            {
                Lock = await lockTask is { } l ? new LockView(l.Id, l.Operation, l.Who, l.RunUrl, l.AcquiredAt, l.ExpiresAt) : null,
                Deployed = ToView(await deployedTask),
                LastRelease = releases.Count > 0 ? ToView(releases[0]) : null,
                FailedLast7Days = releases.Count(r => r.Outcome != ReleaseOutcome.Succeeded && now - r.At <= TimeSpan.FromDays(7)),
                Drift = Merge(await driftTask, driftReports.Get(environment.Name))
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the state of {Environment}", environment.Name);
            return view with { Error = ex.Message };
        }
    }

    public static ReleaseView ToView(ReleaseRecord r) => new(
        r.Id, r.Environment, r.Kind.ToString(), r.At, r.Outcome.ToString(), r.Version, r.Tag, r.Commit,
        r.FromEnvironment, r.Actor, r.RunUrl, r.Summary, r.Images.Count);

    private static DeployedView? ToView(DeployedBaseline? b) => b is null ? null : new DeployedView
    {
        ReleaseId = b.ReleaseId,
        At = b.At,
        Version = b.Version,
        Tag = b.Tag,
        Commit = b.Commit,
        Actor = b.Actor,
        RunUrl = b.RunUrl,
        Images = [.. b.Images.Select(i => new ImageView(i.Service, i.Repository, i.Tag, i.Digest))]
    };

    /// <summary>
    /// The newer of the result the CLI's scheduled checks recorded (status only) and the control
    /// plane's own last check (with what drifted).
    /// </summary>
    internal static DriftView? Merge(DriftStatusRecord? recorded, DriftReport? own)
    {
        if (own is not null && (recorded is null || own.CheckedAt >= recorded.CheckedAt))
        {
            return new DriftView
            {
                Status = own.Status,
                Since = recorded?.Status.ToString() == own.Status ? recorded.Since : null,
                CheckedAt = own.CheckedAt,
                Entries = own.Entries,
                Reason = own.Reason
            };
        }

        return recorded is null ? null : new DriftView
        {
            Status = recorded.Status.ToString(),
            Since = recorded.Since,
            CheckedAt = recorded.CheckedAt
        };
    }
}
