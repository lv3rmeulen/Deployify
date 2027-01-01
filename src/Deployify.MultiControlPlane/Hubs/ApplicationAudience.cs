using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Deployify.ControlPlane.Security;
using Deployify.MultiControlPlane.Applications;
using Microsoft.AspNetCore.SignalR;

namespace Deployify.MultiControlPlane.Hubs;

/// <summary>
/// Who is connected to the hub, so that open pages start and stop getting an application's updates
/// when it is added, changed or removed.
/// </summary>
public sealed class ApplicationAudience(IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient> hub)
{
    private readonly ConcurrentDictionary<string, Actor> _connections = new();

    public void Connected(string connection, Actor actor) => _connections[connection] = actor;

    public void Disconnected(string connection) => _connections.TryRemove(connection, out _);

    /// <summary>Puts every connection in or out of the application's group, and tells all of them to look again.</summary>
    /// <param name="application">The application as it is now; null when it was removed.</param>
    public async Task ChangedAsync(string id, ApplicationRuntime? application)
    {
        await Task.WhenAll(_connections.Select(c => application?.CanView(c.Value) == true
            ? hub.Groups.AddToGroupAsync(c.Key, MultiControlPlaneHub.Group(id))
            : hub.Groups.RemoveFromGroupAsync(c.Key, MultiControlPlaneHub.Group(id))));

        // Goes to everyone, so it doesn't say what changed: each page looks up what its user may see.
        await hub.Clients.All.ApplicationsChanged();
    }
}
