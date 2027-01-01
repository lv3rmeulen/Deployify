using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

/// <summary>Who sees and changes what, across applications, with fake CLIs and real (local) state.</summary>
public sealed class ApplicationRegistryTests : IAsyncLifetime
{
    private static readonly Actor s_jan = new("jan", ["developers"]);
    private static readonly Actor s_lies = new("lies", ["release-managers"]);
    private static readonly Actor s_ann = new("ann", []);
    private static readonly RequestInput s_promote = new(RequestKind.Promote, "prod", null, null, null, null);

    private readonly ApplicationsFixture _f = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _f.Registry.StartAsync(Ct);
        await Until(() => _f.Registry.All.All(a => a.IsReady && a.Snapshot.Environments.Count == 3));
    }

    public async ValueTask DisposeAsync()
    {
        await _f.Registry.StopAsync(CancellationToken.None);
        _f.Dispose();
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(25, Ct);
        }

        condition().ShouldBeTrue();
    }

    [Fact]
    public void Everyone_sees_only_the_applications_they_may()
    {
        string[] Seen(Actor? actor) => [.. _f.Registry.VisibleTo(actor).Select(a => a.Id)];

        Seen(s_jan).ShouldBe(["shop"]);                            // a deployer
        Seen(new Actor("sue", ["support"])).ShouldBe(["shop"]);    // a viewer
        Seen(new Actor("bob", [])).ShouldBe(["billing"]);
        Seen(s_ann).ShouldBe(["billing"]);                         // an approver
        Seen(new Actor("eve", [])).ShouldBeEmpty();
        Seen(null).ShouldBeEmpty();
        _f.Registry.Find(s_jan, "billing").ShouldBeNull();
        _f.Registry.Find(s_jan, "SHOP").ShouldNotBeNull();
    }

    [Fact]
    public async Task An_application_you_may_not_see_looks_like_one_that_does_not_exist()
    {
        var hidden = await _f.Registry.CreateAsync(s_jan, "billing", s_promote, "https://x.test", Ct);
        var missing = await _f.Registry.CreateAsync(s_jan, "nothing", s_promote, "https://x.test", Ct);

        hidden.Error.ShouldBe("There is no application 'billing'.");
        missing.Error.ShouldBe("There is no application 'nothing'.");
        (await _f.Registry.ReleaseLockAsync(s_jan, "billing", "prod", "x", Ct)).ShouldBe("There is no application 'billing'.");
        _f.Cli["billing"].Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_runs_in_its_own_application_and_links_to_its_page_there()
    {
        var created = await _f.Registry.CreateAsync(s_jan, "shop", s_promote, "https://x.test/", Ct);
        created.Error.ShouldBeNull();
        var request = created.Request!;
        request.Url.ShouldBe($"https://x.test/apps/shop/requests/prod/{request.Id}");

        (await _f.Registry.DecideAsync(s_jan, "shop", "prod", request.Id, true, null, Ct)).Error.ShouldBe("You are not an approver of prod.");
        // ann approves billing, which gives her nothing in shop.
        (await _f.Registry.DecideAsync(s_ann, "shop", "prod", request.Id, true, null, Ct)).Error.ShouldBe("There is no application 'shop'.");
        (await _f.Registry.DecideAsync(s_lies, "shop", "prod", request.Id, true, null, Ct)).Error.ShouldBeNull();

        await Until(() => _f.App("shop").Requests.Get("prod", request.Id)!.Status == RequestStatus.Succeeded);
        _f.Cli["shop"].RunCommands.Select(c => c[0]).ShouldBe(["promote", "apply"]);
        _f.Cli["billing"].Calls.ShouldBeEmpty();
        _f.App("billing").Requests.List().ShouldBeEmpty();
    }

    [Fact]
    public async Task Refusals_name_the_settings_where_they_are()
    {
        var result = await _f.Registry.CreateAsync(s_jan, "shop", s_promote with { Environment = "staging" }, "https://x.test", Ct);

        result.Error.ShouldBe("staging is view-only here: it has no rules under MultiControlPlane:Applications:shop:Environments:staging.");
    }

    [Fact]
    public async Task Applications_that_come_to_share_their_state_are_not_changed_any_more()
    {
        var request = (await _f.Registry.CreateAsync(s_jan, "shop", s_promote, "https://x.test", Ct)).Request!;
        _f.WriteState("shop", ApplicationsFixture.S3State());
        _f.WriteState("billing", ApplicationsFixture.S3State());

        var approved = await _f.Registry.DecideAsync(s_lies, "shop", "prod", request.Id, true, null, Ct);

        approved.Error.ShouldNotBeNull().ShouldContain("keep their state in the same place");
        _f.Cli["shop"].RunCommands.ShouldBeEmpty();
    }

    [Fact]
    public async Task It_does_not_start_when_two_applications_share_their_state()
    {
        using var f = new ApplicationsFixture();
        f.WriteState("shop", ApplicationsFixture.S3State());
        f.WriteState("billing", ApplicationsFixture.S3State());

        (await Should.ThrowAsync<InvalidOperationException>(() => f.Registry.StartAsync(Ct))).Message
            .ShouldContain("Give each application its own State.Prefix");
    }

    [Fact]
    public async Task Nothing_can_be_requested_before_the_stored_requests_are_loaded()
    {
        using var f = new ApplicationsFixture();

        (await f.Registry.CreateAsync(s_jan, "shop", s_promote, "https://x.test", Ct)).Error.ShouldNotBeNull().ShouldContain("still being loaded");
    }

    [Fact]
    public async Task One_application_that_cannot_be_read_leaves_the_others_working()
    {
        _f.WriteState("billing", "{ not json");

        await Until(() => _f.App("billing").Snapshot.Error is not null);
        (await _f.Registry.CreateAsync(s_jan, "shop", s_promote, "https://x.test", Ct)).Error.ShouldBeNull();
    }
}
