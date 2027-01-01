using System;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Applications;
using Deployify.MultiControlPlane.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Deployify.MultiControlPlane.Hubs;

/// <summary>What the hub sends to connected pages, each with the ID of the application it is about.</summary>
public interface IMultiControlPlaneClient
{
    /// <summary>An application was added, changed or removed.</summary>
    Task ApplicationsChanged();

    /// <summary>The application's deployment state changed: a deploy, a lock, a drift result, a request.</summary>
    Task SnapshotUpdated(string application, ControlPlaneSnapshot snapshot);

    /// <summary>A request was made, decided on, started or finished. Sent without its log.</summary>
    Task RequestUpdated(string application, DeploymentRequest request);

    /// <summary>A line of a running request's output, to the pages watching it.</summary>
    Task RunOutput(string application, string environment, string requestId, RunLine line);
}

/// <summary>
/// The app's real-time channel, at <c>/hubs/multi-control-plane</c>. A connection gets updates of
/// the applications its user may see, and no others. The hub only reports: requests and approvals go
/// through the pages.
/// </summary>
[Authorize(Policy = MultiControlPlanePolicies.Hub)]
public sealed class MultiControlPlaneHub(ApplicationRegistry applications, ApplicationAudience audience) : Hub<IMultiControlPlaneClient>
{
    public const string Path = "/hubs/multi-control-plane";

    public override async Task OnConnectedAsync()
    {
        var actor = Actor.From(Context.User);
        if (actor is not null)
        {
            // First, so an application added right now isn't missed between the two.
            audience.Connected(Context.ConnectionId, actor);
        }

        foreach (var app in applications.VisibleTo(actor))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, Group(app.Id));
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        audience.Disconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Starts sending a request's run output here, and returns the request with its output so far.
    /// Null when it doesn't exist or the user may not see its application.
    /// </summary>
    public async Task<DeploymentRequest?> WatchRequest(string application, string environment, string id)
    {
        if (applications.Find(Actor.From(Context.User), application) is not { } app ||
            app.Requests.Get(environment, id) is not { } request)
        {
            return null;
        }

        // Joined before the output is read, so no line falls in between.
        await Groups.AddToGroupAsync(Context.ConnectionId, RequestGroup(app.Id, request.Environment, request.Id));
        return app.Requests.Get(environment, id);
    }

    public Task UnwatchRequest(string application, string environment, string id)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, RequestGroup(application, environment, id));

    /// <summary>The connections that may see <paramref name="application"/>.</summary>
    public static string Group(string application) => $"app:{application.ToLowerInvariant()}";

    public static string RequestGroup(string application, string environment, string id)
        => $"{Group(application)}/{Deployify.ControlPlane.Hubs.ControlPlaneHub.Group(environment, id)}";
}
