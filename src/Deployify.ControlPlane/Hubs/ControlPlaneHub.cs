using System;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.State;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Deployify.ControlPlane.Hubs;

/// <summary>What the hub sends to connected pages.</summary>
public interface IControlPlaneClient
{
    /// <summary>Deployment state changed: a deploy, a lock, a drift result, a request.</summary>
    Task SnapshotUpdated(ControlPlaneSnapshot snapshot);

    /// <summary>A request was made, decided on, started or finished. Sent without its log.</summary>
    Task RequestUpdated(DeploymentRequest request);

    /// <summary>A line of a running request's output, to the pages watching it.</summary>
    Task RunOutput(string environment, string requestId, RunLine line);
}

/// <summary>
/// The control plane's real-time channel, at <c>/hubs/control-plane</c>. Every page gets snapshot
/// and request updates; a request's page also joins its group for the live run output. Changes
/// (requests, approvals) go through the pages, not the hub: it only reports.
/// </summary>
[Authorize(Policy = ControlPlanePolicies.Hub)]
public sealed class ControlPlaneHub(SnapshotStore snapshots, RequestService requests) : Hub<IControlPlaneClient>
{
    public const string Path = "/hubs/control-plane";

    public ControlPlaneSnapshot GetSnapshot() => snapshots.Current;

    /// <summary>Starts sending <paramref name="id"/>'s run output here, and returns the request with its output so far.</summary>
    public async Task<DeploymentRequest?> WatchRequest(string environment, string id)
    {
        if (requests.Get(environment, id) is not { } request)
        {
            return null;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, Group(request.Environment, request.Id));
        return request;
    }

    public Task UnwatchRequest(string environment, string id)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(environment, id));

    public static string Group(string environment, string id) => $"request:{environment.ToLowerInvariant()}/{id}";
}

/// <summary>Sends hub messages from services.</summary>
public sealed class HubNotifier(IHubContext<ControlPlaneHub, IControlPlaneClient> hub)
{
    public Task SnapshotAsync(ControlPlaneSnapshot snapshot) => hub.Clients.All.SnapshotUpdated(snapshot);

    public Task RequestAsync(DeploymentRequest request) => hub.Clients.All.RequestUpdated(request with { Log = [] });

    public Task RunOutputAsync(DeploymentRequest request, RunLine line)
        => hub.Clients.Group(ControlPlaneHub.Group(request.Environment, request.Id)).RunOutput(request.Environment, request.Id, line);
}

public static class ControlPlanePolicies
{
    /// <summary>A viewer, signed in through the browser (cookie or development user) or with a hub token.</summary>
    public const string Hub = "ControlPlaneHub";

    /// <summary>Signed in through the browser, viewer or not: for signing out.</summary>
    public const string SignedIn = "ControlPlaneSignedIn";
}
