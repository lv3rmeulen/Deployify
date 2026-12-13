using System.Linq;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;

namespace Deployify.ControlPlane.Security;

/// <summary>The access rules, on their own so they can be tested without a web host.</summary>
public static class AccessPolicy
{
    /// <summary>
    /// Whether <paramref name="actor"/> may open the control plane: everyone when
    /// <see cref="ControlPlaneOptions.Viewers"/> is empty, otherwise the viewers and the deployers
    /// and approvers of any environment.
    /// </summary>
    public static bool CanView(Actor actor, ControlPlaneOptions options)
        => options.Viewers.Count == 0 ||
           actor.Matches(options.Viewers) ||
           options.Environments.Values.Any(p => actor.Matches(p.Deployers) || actor.Matches(p.Approvers));

    /// <summary>Approvers and deployers. Nobody, for an environment the configuration doesn't list.</summary>
    public static bool CanRequest(Actor actor, EnvironmentPolicy policy)
        => !policy.IsViewOnly && (actor.Matches(policy.Deployers) || actor.Matches(policy.Approvers));

    /// <summary>Why <paramref name="actor"/> can't approve or reject <paramref name="request"/>, or null when they can.</summary>
    public static string? WhyNotDecide(Actor actor, DeploymentRequest request, EnvironmentPolicy policy)
    {
        if (request.Status != RequestStatus.Pending)
        {
            return "The request is no longer waiting for approval.";
        }

        if (policy.Approvers.Count == 0)
        {
            return $"No approvers are configured for {request.Environment} (ControlPlane:Environments:{request.Environment}:Approvers).";
        }

        if (!actor.Matches(policy.Approvers))
        {
            return $"You are not an approver of {request.Environment}.";
        }

        if (request.RequestedById is null)
        {
            // Made before requester IDs were stored: there is no telling whether it is the approver's own.
            return "This request doesn't record who made it. Cancel it and make it again.";
        }

        if (actor.Is(request.RequestedById))
        {
            return "You can't approve your own request.";
        }

        if (request.Decisions.Any(d => actor.Is(d.ById)))
        {
            return "You have already decided on this request.";
        }

        return null;
    }

    /// <summary>The requester, or an approver, while it hasn't started.</summary>
    public static bool CanCancel(Actor actor, DeploymentRequest request, EnvironmentPolicy policy)
        => request.Status == RequestStatus.Pending && (actor.Is(request.RequestedById) || actor.Matches(policy.Approvers));

    public static bool IsApproved(DeploymentRequest request)
        => request.Decisions.Count(d => d.Approved) >= request.RequiredApprovals;

    /// <summary>Approvers may release a lock another run left behind.</summary>
    public static bool CanReleaseLock(Actor actor, EnvironmentPolicy policy) => !policy.IsViewOnly && actor.Matches(policy.Approvers);
}
