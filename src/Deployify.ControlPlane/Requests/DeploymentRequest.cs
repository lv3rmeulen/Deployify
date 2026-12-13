using System;
using System.Collections.Generic;

namespace Deployify.ControlPlane.Requests;

public enum RequestKind
{
    /// <summary><c>promote --from --to</c>, then <c>apply --require-digest</c> in the target environment.</summary>
    Promote,

    /// <summary><c>rollback</c>: restore what ran before the last rollout (or the one named).</summary>
    Rollback
}

public enum RequestStatus
{
    /// <summary>Waiting for approvals.</summary>
    Pending,

    /// <summary>Approved, waiting for another run in the same environment to finish.</summary>
    Queued,

    Running,
    Succeeded,
    Failed,
    Rejected,
    Cancelled
}

/// <summary>
/// A request to change an environment, its approvals and its run. Stored in the environment's
/// own state backend at <c>{prefix}/{env}/control-plane/requests/{id}.json</c>, next to the release
/// history it leads to, so it needs no database and survives a restart.
/// </summary>
public sealed record DeploymentRequest
{
    public const int CurrentFormat = 1;

    public int FormatVersion { get; init; } = CurrentFormat;

    /// <summary>Sorts by creation time: <c>yyyyMMddTHHmmssZ-xxxxxx</c>.</summary>
    public required string Id { get; init; }

    public required RequestKind Kind { get; init; }

    /// <summary>The environment that changes.</summary>
    public required string Environment { get; init; }

    /// <summary>For a promote: where the images come from.</summary>
    public string? FromEnvironment { get; init; }

    /// <summary>For a promote: the tag to promote; null for the source environment's configured tag.</summary>
    public string? ImageTag { get; init; }

    /// <summary>For a rollback: the rollout to undo; null for the last one.</summary>
    public string? RolloutId { get; init; }

    /// <summary>The requester's name, as shown.</summary>
    public required string RequestedBy { get; init; }

    /// <summary>The requester's user ID; who may approve is decided on it. Null in requests made before it was stored.</summary>
    public string? RequestedById { get; init; }

    public required DateTimeOffset RequestedAt { get; init; }

    public string? Note { get; init; }

    /// <summary>The request's page; release records link back to it (<c>DEPLOYIFY_RUN_URL</c>).</summary>
    public string? Url { get; init; }

    public RequestStatus Status { get; init; } = RequestStatus.Pending;

    /// <summary>The environment's rule when the request was made; a later change doesn't apply to it.</summary>
    public int RequiredApprovals { get; init; }

    public IReadOnlyList<Decision> Decisions { get; init; } = [];

    /// <summary>What the CLI said would happen, when the request was made.</summary>
    public Preview? Preview { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>The commands the run ran, with their exit codes.</summary>
    public IReadOnlyList<RunStep> Steps { get; init; } = [];

    /// <summary>Why the run failed, or was never started.</summary>
    public string? Error { get; init; }

    /// <summary>The run's output, the last <see cref="RequestStore.KeptLogLines"/> lines.</summary>
    public IReadOnlyList<RunLine> Log { get; init; } = [];

    public bool IsOpen => Status is RequestStatus.Pending or RequestStatus.Queued or RequestStatus.Running;

    public string Describe() => Kind switch
    {
        RequestKind.Promote => $"Promote {FromEnvironment} → {Environment}" + (ImageTag is null ? "" : $" ({ImageTag})"),
        RequestKind.Rollback => $"Roll back {Environment}" + (RolloutId is null ? "" : $" ({RolloutId})"),
        _ => Kind.ToString()
    };
}

/// <summary>An approval or a rejection.</summary>
/// <param name="By">The approver's name, as shown.</param>
public sealed record Decision(string By, bool Approved, DateTimeOffset At, string? Note)
{
    /// <summary>The approver's user ID. Null in decisions made before it was stored.</summary>
    public string? ById { get; init; }
}

public sealed record RunStep(string Command, int? ExitCode, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

public sealed record RunLine(DateTimeOffset At, string Text, bool IsError);

/// <summary>
/// The preview of a request: for a promote, <c>promote --dry-run</c> and <c>plan</c> of the target
/// environment; for a rollback, the rollout it would undo (<c>status</c>).
/// </summary>
public sealed record Preview
{
    public required DateTimeOffset At { get; init; }

    /// <summary>The tag the promote would record.</summary>
    public string? ImageTag { get; init; }

    public IReadOnlyList<PreviewImage> Images { get; init; } = [];

    /// <summary>What <c>apply</c> would do with the services, from <c>plan</c>; null when it couldn't run.</summary>
    public PlanSummary? Plan { get; init; }

    public string? RolloutId { get; init; }

    public string? RolloutState { get; init; }

    public DateTimeOffset? RolloutStartedAt { get; init; }

    /// <summary>For a rollback: the services it restores, from <c>rollback --dry-run</c>.</summary>
    public IReadOnlyList<PreviewRestore> Restores { get; init; } = [];

    /// <summary>For a rollback: later rollouts exist, whose changes to these services are undone too.</summary>
    public bool NewerRollouts { get; init; }

    /// <summary>
    /// With <see cref="Options.EnvironmentPolicy.RequireSignature"/>: whether the images a promote
    /// or rollback brings in are signed. Null when not checked.
    /// </summary>
    public bool? SignaturesVerified { get; init; }

    /// <summary>
    /// What the preview's commands reported they would do, by command (<c>plan</c>, <c>promote</c>,
    /// <c>rollback</c>): the run passes each back as <c>--expect-fingerprint</c>, so an approved
    /// request does what its approvers saw or nothing at all. See <see cref="Core.Deployments.DeploymentFingerprint"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Fingerprints { get; init; } = new Dictionary<string, string>();

    public IReadOnlyList<PreviewMessage> Messages { get; init; } = [];
}

/// <summary>A service a rollback restores: to <paramref name="Revision"/>, or out of service when <paramref name="Removes"/>.</summary>
public sealed record PreviewRestore(string Service, string? Revision, bool Removes);

public sealed record PreviewImage(string Service, string Repository, string Tag, string? Digest, bool NeedsCopy, bool? SignatureVerified, string? Problem);

public sealed record PlanSummary(
    IReadOnlyList<string> Create,
    IReadOnlyList<string> Update,
    IReadOnlyList<string> Delete,
    IReadOnlyList<string> Unchanged,
    IReadOnlyList<string> Unknown,
    bool DeletesOnApply,
    bool Blocked,
    string? BlockedReason);

/// <summary><c>severity</c> is <c>info</c>, <c>warning</c> or <c>error</c>, as the CLI's diagnostics spell it.</summary>
public sealed record PreviewMessage(string Severity, string Text, string Source);
