using System;
using System.Collections.Generic;
using System.Linq;

namespace Deployify.ControlPlane.State;

/// <summary>
/// Everything the overview shows, read from deployment state in one pass. Sent whole to the pages
/// over SignalR whenever it changes; small enough for that (no manifests, no settings).
/// </summary>
public sealed record ControlPlaneSnapshot
{
    public static ControlPlaneSnapshot Empty { get; } = new() { At = DateTimeOffset.MinValue };

    public required DateTimeOffset At { get; init; }

    public IReadOnlyList<EnvironmentView> Environments { get; init; } = [];

    /// <summary>Requests waiting for approval, queued or running.</summary>
    public IReadOnlyList<RequestSummary> OpenRequests { get; init; } = [];

    /// <summary>When the control plane last ran <c>deployify drift</c> itself; null when it doesn't.</summary>
    public DateTimeOffset? DriftCheckedAt { get; init; }

    /// <summary>Why the environments couldn't be read at all (no deployify-state.json, say).</summary>
    public string? Error { get; init; }

    public int DriftAlertCount => Environments.Sum(e => e.Drift?.AlertCount ?? 0);

    public int LocksHeld => Environments.Count(e => e.Lock is not null);

    public int PendingApprovals => OpenRequests.Count(r => r.Status == "Pending");

    public int FailedLast7Days => Environments.Sum(e => e.FailedLast7Days);

    /// <summary>Equal when nothing a page shows has changed, so an unchanged poll isn't broadcast.</summary>
    public bool SameAs(ControlPlaneSnapshot other)
        => other.Error == Error && other.DriftCheckedAt == DriftCheckedAt &&
           other.Environments.SequenceEqual(Environments) && other.OpenRequests.SequenceEqual(OpenRequests);
}

public sealed record EnvironmentView
{
    public required string Name { get; init; }

    public required string Target { get; init; }

    public int Order { get; init; }

    public string? PromoteFrom { get; init; }

    public int RequiredApprovals { get; init; }

    /// <summary>The state backend, e.g. <c>s3://bucket</c>.</summary>
    public string? Backend { get; init; }

    public LockView? Lock { get; init; }

    /// <summary>The last successful deploy, which drift checks compare against.</summary>
    public DeployedView? Deployed { get; init; }

    /// <summary>The newest release record of any kind.</summary>
    public ReleaseView? LastRelease { get; init; }

    public int FailedLast7Days { get; init; }

    public DriftView? Drift { get; init; }

    /// <summary>Why this environment's state couldn't be read.</summary>
    public string? Error { get; init; }

    public bool Equals(EnvironmentView? other)
        => other is not null && Name == other.Name && Target == other.Target && Order == other.Order &&
           PromoteFrom == other.PromoteFrom && RequiredApprovals == other.RequiredApprovals && Backend == other.Backend &&
           Equals(Lock, other.Lock) && Equals(Deployed, other.Deployed) && Equals(LastRelease, other.LastRelease) &&
           FailedLast7Days == other.FailedLast7Days && Equals(Drift, other.Drift) && Error == other.Error;

    public override int GetHashCode() => HashCode.Combine(Name, Target, Lock, Deployed, LastRelease, Drift, Error);
}

public sealed record LockView(string Id, string Operation, string Who, string? RunUrl, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);

public sealed record ImageView(string Service, string Repository, string Tag, string? Digest);

public sealed record DeployedView
{
    public string? ReleaseId { get; init; }

    public required DateTimeOffset At { get; init; }

    public string? Version { get; init; }

    public string? Tag { get; init; }

    public string? Commit { get; init; }

    public string? Actor { get; init; }

    public string? RunUrl { get; init; }

    public IReadOnlyList<ImageView> Images { get; init; } = [];

    /// <summary>The version if known, else the tag, shortened like a commit.</summary>
    public string Label => Version ?? (Tag is { Length: > 12 } t ? t[..12] : Tag) ?? "untagged";

    public bool Equals(DeployedView? other)
        => other is not null && ReleaseId == other.ReleaseId && At == other.At && Version == other.Version &&
           Tag == other.Tag && Commit == other.Commit && Actor == other.Actor && RunUrl == other.RunUrl &&
           Images.SequenceEqual(other.Images);

    public override int GetHashCode() => HashCode.Combine(ReleaseId, At, Tag);
}

public sealed record ReleaseView(
    string Id,
    string Environment,
    string Kind,
    DateTimeOffset At,
    string Outcome,
    string? Version,
    string? Tag,
    string? Commit,
    string? FromEnvironment,
    string? Actor,
    string? RunUrl,
    string? Summary,
    int Images);

public sealed record DriftView
{
    /// <summary><c>InSync</c>, <c>Drifted</c>, <c>Unknown</c>, <c>Error</c>, as <c>drift.json</c> or the last check says.</summary>
    public required string Status { get; init; }

    public DateTimeOffset? Since { get; init; }

    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>What drifted, from the control plane's own last drift check; empty when it doesn't run them.</summary>
    public IReadOnlyList<DriftEntryView> Entries { get; init; } = [];

    public string? Reason { get; init; }

    /// <summary>One alert per drifted service; one for a drifted environment whose details aren't known.</summary>
    public int AlertCount => Status == "Drifted" ? Math.Max(1, Entries.Select(e => e.Service).Distinct().Count()) : 0;

    public bool Equals(DriftView? other)
        => other is not null && Status == other.Status && Since == other.Since && CheckedAt == other.CheckedAt &&
           Reason == other.Reason && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => HashCode.Combine(Status, Since, CheckedAt);
}

public sealed record DriftEntryView(string Service, string Kind, string? Field, string? Live, string? Deployed);

public sealed record RequestSummary(
    string Id,
    string Environment,
    string Kind,
    string Title,
    string Status,
    string RequestedBy,
    DateTimeOffset RequestedAt,
    int Approvals,
    int RequiredApprovals)
{
    /// <summary>The requester's user ID, so a page can tell the requester's own requests apart.</summary>
    public string? RequestedById { get; init; }
}
