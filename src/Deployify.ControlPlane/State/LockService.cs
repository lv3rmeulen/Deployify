using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Security;
using Deployify.Core.State;
using Microsoft.Extensions.Logging;

namespace Deployify.ControlPlane.State;

/// <summary>Releases a lock that a run left behind, the way <c>deployify state unlock</c> does.</summary>
public sealed class LockService(EnvironmentCatalog catalog, StateRefresher refresher, ILogger<LockService> logger)
{
    /// <summary>Null when released (or already free); otherwise why not.</summary>
    public async Task<string?> ReleaseAsync(Actor actor, string environmentName, string lockId, CancellationToken ct = default)
    {
        if (await catalog.FindAsync(environmentName, ct) is not { } environment)
        {
            return $"There is no environment '{environmentName}'.";
        }

        if (!AccessPolicy.CanReleaseLock(actor, environment.Policy))
        {
            return $"Only approvers of {environment.Name} can release its lock.";
        }

        try
        {
            await using var state = catalog.Open(environment);
            await StateLease.ForceUnlockAsync(state.Backend, state.LockKey, lockId, ct);
            logger.LogWarning("{Actor} released lock {LockId} of {Environment}", actor.Name, lockId, environment.Name);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Most often another run took the lock since the page was drawn: its id no longer matches.
            return ex.Message;
        }
        finally
        {
            refresher.RequestRefresh();
        }
    }
}
