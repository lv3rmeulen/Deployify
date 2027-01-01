using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.State;
using Microsoft.AspNetCore.SignalR;

namespace Deployify.MultiControlPlane.Hubs;

/// <summary>
/// The hub as one application's services see it. They send what the single-application control
/// plane's hub sends; this adds the application, and sends it only to the connections that may see it.
/// </summary>
internal sealed class ApplicationHubContext(string application, IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient> hub)
    : IHubContext<ControlPlaneHub, IControlPlaneClient>, IHubClients<IControlPlaneClient>
{
    public IHubClients<IControlPlaneClient> Clients => this;

    public IGroupManager Groups => throw Unused();

    /// <summary>"All" of this application: its viewers.</summary>
    public IControlPlaneClient All => new Sender(application, hub.Clients.Group(MultiControlPlaneHub.Group(application)));

    /// <param name="groupName">A <see cref="ControlPlaneHub.Group"/>: the watchers of a request.</param>
    public IControlPlaneClient Group(string groupName)
        => new Sender(application, hub.Clients.Group($"{MultiControlPlaneHub.Group(application)}/{groupName}"));

    public IControlPlaneClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw Unused();

    public IControlPlaneClient Client(string connectionId) => throw Unused();

    IControlPlaneClient IHubClients<IControlPlaneClient>.Clients(IReadOnlyList<string> connectionIds) => throw Unused();

    public IControlPlaneClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw Unused();

    IControlPlaneClient IHubClients<IControlPlaneClient>.Groups(IReadOnlyList<string> groupNames) => throw Unused();

    public IControlPlaneClient User(string userId) => throw Unused();

    public IControlPlaneClient Users(IReadOnlyList<string> userIds) => throw Unused();

    // HubNotifier only sends to everyone and to a request's group. Anything else would need a
    // decision on who may see it first.
    private static NotSupportedException Unused() => new("An application's services only send to its viewers and to a request's watchers.");

    private sealed class Sender(string application, IMultiControlPlaneClient client) : IControlPlaneClient
    {
        public Task SnapshotUpdated(ControlPlaneSnapshot snapshot) => client.SnapshotUpdated(application, snapshot);

        public Task RequestUpdated(DeploymentRequest request) => client.RequestUpdated(application, request);

        public Task RunOutput(string environment, string requestId, RunLine line) => client.RunOutput(application, environment, requestId, line);
    }
}
