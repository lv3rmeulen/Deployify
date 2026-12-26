using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Deployify.Core.State;

namespace Deployify.Core.Lifecycle;

/// <summary>How a prune ended.</summary>
public enum PruneStatus
{
    /// <summary>Services that left the manifest were removed (or only dropped from state, being gone already).</summary>
    Pruned,

    /// <summary>Nothing had left the manifest.</summary>
    NothingToPrune,

    /// <summary>The prune didn't start: the target can't prune, it couldn't tell what is unused, or the safety check refused.</summary>
    Refused,

    /// <summary>The prune started and stopped at a service it couldn't remove.</summary>
    Failed
}

/// <summary>What <see cref="Pruner.RunAsync"/> did.</summary>
public sealed class PruneOutcome
{
    public required PruneStatus Status { get; init; }

    /// <summary>What the prune set out to remove; null when it couldn't work that out.</summary>
    public RemovalPlan? Plan { get; init; }

    /// <summary>The removal, when one ran.</summary>
    public RemovalResult? Removal { get; init; }

    /// <summary>Why it was refused or failed, as one sentence; null when it succeeded.</summary>
    public string? Reason { get; init; }

    /// <summary>True when the safety check refused it, so forcing it would let it run.</summary>
    public bool NeedsForce { get; init; }

    public bool Succeeded => Status is PruneStatus.Pruned or PruneStatus.NothingToPrune;
}

/// <summary>What <see cref="Pruner.RunAsync"/> prunes.</summary>
public sealed class PruneRequest
{
    public required IDeploymentTarget Target { get; init; }
    public required AspireManifest Manifest { get; init; }
    public required EnvironmentConfig Config { get; init; }
    public required string EnvironmentName { get; init; }
    public required StateSession State { get; init; }

    /// <summary>The plan of the deploy this prune follows. A plan with unchecked services stops the prune.</summary>
    public PlanResult? Plan { get; init; }

    /// <summary>Prune even when the safety check refuses: every service, or more than half of them.</summary>
    public bool Force { get; init; }

    /// <summary>How the caller forces a prune, for the refusal message (<c>pass --force-prune</c>).</summary>
    public string ForceHint { get; init; } = "pass --force-prune";

    /// <summary>Called with the removal plan once it is known, before anything is removed.</summary>
    public Action<RemovalPlan>? OnPlan { get; init; }

    public Action<RolloutProgress>? OnProgress { get; init; }
}

/// <summary>
/// Removes the services that left the manifest, after a successful deploy: only ones in this
/// environment's state that the target still marks as Deployify's. It never prunes from a guess:
/// when the plan couldn't check a service, or the target can't list what it manages, nothing is
/// removed. Shared by <c>apply --prune</c>, <c>ci --prune</c> and <c>aspire deploy</c>.
/// </summary>
public static class Pruner
{
    public static async Task<PruneOutcome> RunAsync(PruneRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Target;

        if (target.GetCapability<IResourceLifecycle>() is not { } lifecycle)
        {
            return Refused($"{target.DisplayName} can't prune yet; nothing was removed.");
        }

        if (request.Plan is { UnknownCount: > 0 } plan)
        {
            return Refused($"Not pruning: plan could not check {string.Join(", ", plan.UnknownNames)}, so it can't be sure what is unused.");
        }

        RemovalPlan removal;
        try
        {
            // A run-once job is wanted too, though not as a service. Its name can still be in the inventory
            // (from when it ran as one) and on the platform (on Kubernetes, the namespace it runs in), and
            // every target's job run removes the service of that name itself; pruning it would delete
            // what the job uses.
            var desired = (await target.ExplainAsync(request.Manifest, request.Config, ct))
                .Select(e => e.Name).Concat(request.Manifest.JobNames()).ToHashSet(StringComparer.Ordinal);
            var inventory = await request.State.Inventory.LoadAsync(ct);
            var managed = await lifecycle.ListManagedAsync(request.Config, ct);
            var candidates = inventory.Services.Select(s => s.Name).Concat(managed.Select(m => m.Name))
                .Where(s => !desired.Contains(s));
            removal = RemovalPlanner.Build(candidates, inventory, managed, request.EnvironmentName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreachable platform looks like an empty one.
            return Refused($"Not pruning: could not list what Deployify manages on {target.DisplayName}: {ex.Message}");
        }

        request.OnPlan?.Invoke(removal);
        if (removal.IsEmpty)
        {
            return new PruneOutcome { Status = PruneStatus.NothingToPrune, Plan = removal };
        }

        if (RemovalPlanner.PruneSafetyCheck(removal) is { } reason && !request.Force)
        {
            return new PruneOutcome
            {
                Status = PruneStatus.Refused,
                Plan = removal,
                NeedsForce = true,
                Reason = $"Not pruning: {reason}. Check the manifest, then {request.ForceHint} if that is really intended."
            };
        }

        var result = await ServiceRemover.RunAsync(new RemovalRequest
        {
            Target = target,
            Lifecycle = lifecycle,
            Config = request.Config,
            EnvironmentName = request.EnvironmentName,
            State = request.State,
            Plan = removal,
            Operation = RolloutOperation.Prune,
            OnProgress = request.OnProgress
        }, ct);

        return result.Succeeded
            ? new PruneOutcome { Status = PruneStatus.Pruned, Plan = removal, Removal = result }
            : new PruneOutcome
            {
                Status = PruneStatus.Failed,
                Plan = removal,
                Removal = result,
                Reason = $"Prune stopped at {result.FailedService}: {result.Error ?? ""}".TrimEnd()
            };
    }

    private static PruneOutcome Refused(string reason) => new() { Status = PruneStatus.Refused, Reason = reason };
}
