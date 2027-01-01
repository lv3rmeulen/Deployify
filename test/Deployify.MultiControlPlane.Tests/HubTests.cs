using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

/// <summary>Live updates only go to people who may see the application they are about.</summary>
public sealed class HubTests : IDisposable
{
    private readonly ApplicationsFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static ClaimsPrincipal User(string id, params string[] roles)
        => new(new ClaimsIdentity([new Claim("name", id), new Claim(Actor.IdClaimType, id), .. roles.Select(r => new Claim("roles", r))], "Test", "name", "roles"));

    private (MultiControlPlaneHub Hub, IGroupManager Groups) HubFor(ClaimsPrincipal user)
    {
        var context = Substitute.For<HubCallerContext>();
        context.User.Returns(user);
        context.ConnectionId.Returns("c1");
        var groups = Substitute.For<IGroupManager>();
        return (new MultiControlPlaneHub(_f.Registry, _f.Audience) { Context = context, Groups = groups }, groups);
    }

    [Fact]
    public async Task A_connection_joins_the_applications_its_user_may_see()
    {
        var (hub, groups) = HubFor(User("jan", "developers"));

        await hub.OnConnectedAsync();

        await groups.Received(1).AddToGroupAsync("c1", "app:shop", Arg.Any<CancellationToken>());
        groups.ReceivedCalls().Count().ShouldBe(1);
    }

    [Fact]
    public async Task Open_pages_start_and_stop_getting_an_applications_updates_as_it_comes_and_goes()
    {
        await HubFor(User("jan", "developers")).Hub.OnConnectedAsync();
        var groups = Substitute.For<IGroupManager>();
        _f.Hub.Groups.Returns(groups);

        await _f.Audience.ChangedAsync("shop", _f.App("shop"));
        await groups.Received(1).AddToGroupAsync("c1", "app:shop", Arg.Any<CancellationToken>());

        await _f.Audience.ChangedAsync("billing", _f.App("billing")); // jan may not see it
        await groups.Received(1).RemoveFromGroupAsync("c1", "app:billing", Arg.Any<CancellationToken>());

        await _f.Audience.ChangedAsync("shop", null);
        await groups.Received(1).RemoveFromGroupAsync("c1", "app:shop", Arg.Any<CancellationToken>());
        await _f.Hub.Clients.All.Received(3).ApplicationsChanged();
    }

    [Fact]
    public async Task A_run_in_an_application_you_may_not_see_cannot_be_watched()
    {
        var (hub, groups) = HubFor(User("jan", "developers"));

        (await hub.WatchRequest("billing", "prod", "x")).ShouldBeNull();

        groups.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_applications_updates_go_to_its_own_groups_with_its_id()
    {
        var clients = Substitute.For<IHubClients<IMultiControlPlaneClient>>();
        var viewers = Substitute.For<IMultiControlPlaneClient>();
        var watchers = Substitute.For<IMultiControlPlaneClient>();
        clients.Group("app:shop").Returns(viewers);
        clients.Group(MultiControlPlaneHub.RequestGroup("shop", "prod", "q1")).Returns(watchers);
        _f.Hub.Clients.Returns(clients);
        var notifier = new HubNotifier(new ApplicationHubContext("shop", _f.Hub));
        var request = new DeploymentRequest { Id = "q1", Kind = RequestKind.Promote, Environment = "prod", RequestedBy = "jan", RequestedAt = DateTimeOffset.UnixEpoch };
        var line = new RunLine(DateTimeOffset.UnixEpoch, "hi", false);

        await notifier.SnapshotAsync(ControlPlaneSnapshot.Empty);
        await notifier.RequestAsync(request);
        await notifier.RunOutputAsync(request, line);

        await viewers.Received(1).SnapshotUpdated("shop", ControlPlaneSnapshot.Empty);
        await viewers.Received(1).RequestUpdated("shop", Arg.Is<DeploymentRequest>(r => r.Id == "q1"));
        await watchers.Received(1).RunOutput("shop", "prod", "q1", line);
        await viewers.DidNotReceiveWithAnyArgs().RunOutput(default!, default!, default!, default!);
        _ = clients.DidNotReceive().All;
    }

    [Theory]
    [InlineData("bob", true)]
    [InlineData("eve", false)]
    [InlineData("root", true, "admins")]
    public async Task Only_people_who_may_see_an_application_get_in(string user, bool allowed, params string[] roles)
    {
        var context = new AuthorizationHandlerContext([new AnyApplicationRequirement()], User(user, roles), null);

        await new AnyApplicationHandler(_f.Registry).HandleAsync(context);

        context.HasSucceeded.ShouldBe(allowed);
    }
}
