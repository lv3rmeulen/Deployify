using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>
/// Health-gated rollouts on App Platform: one deployment per component, built on the spec that
/// serves, and a failed deployment counts as reverted because the previous one stays live.
/// </summary>
public sealed class DoRolloutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DoFixtures.TempDir _dir = new();
    private readonly FakeDigitalOceanApi _api = new() { DeploymentPhases = new() };

    public void Dispose() => _dir.Dispose();

    private DoDeploymentTarget Target(string? token = "dop_v1_test")
        => new(Substitute.For<IPublisher>(), NullLogger<DoDeploymentTarget>.Instance)
        {
            ApiFactory = _ => _api,
            GetVariable = name => name == "DIGITALOCEAN_ACCESS_TOKEN" ? token : null,
            PollInterval = TimeSpan.Zero
        };

    private static readonly EnvironmentConfig Config = DoFixtures.Config(c => c.AppName = "shop");

    /// <summary>Two public containers, web and api.</summary>
    private static AspireManifest Shop(string webTag = "2", string apiTag = "2")
    {
        var web = DoFixtures.Single("web", $"ghcr.io/acme/web:{webTag}").Resources["web"];
        var api = DoFixtures.Single("api", $"ghcr.io/acme/api:{apiTag}").Resources["api"];
        return new AspireManifest { Resources = new Dictionary<string, AspireResource> { ["web"] = web, ["api"] = api } };
    }

    /// <summary>The spec a full apply of <paramref name="manifest"/> writes, deployed and live.</summary>
    private async Task<DoApp> DeployedAsync(AspireManifest manifest)
    {
        var target = Target();
        var spec = await GeneratedSpecAsync(target, manifest);
        return _api.Existing(spec);
    }

    private async Task<JsonObject> GeneratedSpecAsync(DoDeploymentTarget target, AspireManifest manifest)
    {
        var files = await target.GenerateAsync(manifest, Config, _dir.Path, Ct);
        return JsonNode.Parse(await System.IO.File.ReadAllTextAsync(files.Single(), Ct))!.AsObject();
    }

    private static string? Image(JsonObject spec, string component)
        => spec["services"]!.AsArray().First(s => s!["name"]!.GetValue<string>() == component)!["image"]!["tag"]?.GetValue<string>();

    [Fact]
    public async Task ANewApp_IsCreatedWithTheFirstComponentOnly()
    {
        var target = Target();

        (await target.CaptureAsync(Shop(), Config, "web", Ct)).Existed.ShouldBeFalse();
        var applied = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        var app = _api.Apps.Values.ShouldHaveSingleItem();
        app.Spec["services"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ShouldBe(["web"]);
        app.Spec["ingress"]!["rules"]!.AsArray().ShouldAllBe(r => r!["component"]!["name"]!.GetValue<string>() == "web");
        applied.Revision.ShouldBe(app.PendingDeploymentId);
    }

    [Fact]
    public async Task AnUpdate_ChangesOneComponent_OnTheSpecThatServes()
    {
        var live = await DeployedAsync(Shop(webTag: "1", apiTag: "1"));
        var target = Target();

        var snapshot = await target.CaptureAsync(Shop(), Config, "web", Ct);
        var applied = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);

        snapshot.Existed.ShouldBeTrue();
        snapshot.Revision.ShouldBe(live.ActiveDeploymentId);
        applied.Success.ShouldBeTrue(applied.Error);
        var spec = _api.Apps[live.Id].Spec;
        Image(spec, "web").ShouldBe("2");
        Image(spec, "api").ShouldBe("1"); // its own rollout comes next
    }

    [Fact]
    public async Task AComponentThatDidntChange_IsntDeployed_AndTheServingDeploymentIsWatched()
    {
        var live = await DeployedAsync(Shop());
        _api.Calls.Clear();

        var applied = await Target().ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);

        applied.Revision.ShouldBe(live.ActiveDeploymentId);
        _api.Calls.ShouldNotContain(c => c.StartsWith("update app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeploymentThatGoesLive_IsHealthy()
    {
        await DeployedAsync(Shop(webTag: "1"));
        var target = Target();
        var applied = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);
        _api.PhasesFor[applied.Revision!] = new(["BUILDING", "ACTIVE"]);

        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Progressing);
        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Fact]
    public async Task ADeploymentThatFails_LeavesThePreviousOneLive_WhichCountsAsReverted()
    {
        var live = await DeployedAsync(Shop(webTag: "1"));
        var target = Target();
        var applied = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);
        _api.PhasesFor[applied.Revision!] = new(["ERROR"]);

        var observed = await target.ObserveAsync(Config, "web", applied.Revision!, Ct);

        observed.State.ShouldBe(HealthState.RevertedByPlatform);
        observed.Revision.ShouldBe(live.ActiveDeploymentId);
        observed.Detail!.ShouldContain("App Platform kept");
    }

    [Fact]
    public async Task AFailedFirstDeployment_OfANewApp_Fails()
    {
        var target = Target();
        var applied = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);
        _api.PhasesFor[applied.Revision!] = new(["ERROR"]);

        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Failed);
    }

    [Fact]
    public async Task TheNextComponent_IsBuiltOnWhatServes_NotOnAFailedChange()
    {
        var live = await DeployedAsync(Shop(webTag: "1", apiTag: "1"));
        var target = Target();
        var web = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);
        _api.PhasesFor[web.Revision!] = new(["ERROR"]);

        await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "api", Ct);

        var spec = _api.Apps[live.Id].Spec;
        Image(spec, "web").ShouldBe("1");
        Image(spec, "api").ShouldBe("2");
    }

    [Fact]
    public async Task Restore_PutsTheComponentBackAsItServedBefore_AsADeploymentOfItsOwn()
    {
        var live = await DeployedAsync(Shop(webTag: "1", apiTag: "1"));
        var target = Target();
        var snapshot = await target.CaptureAsync(Shop(), Config, "web", Ct);
        var web = await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);
        _api.PhasesFor[web.Revision!] = new(["ACTIVE"]);
        await target.ObserveAsync(Config, "web", web.Revision!, Ct);

        var restoring = await target.RestoreAsync(Config, snapshot, Ct);

        restoring.ShouldNotBeNull();
        restoring.ShouldNotBe(web.Revision);
        Image(_api.Apps[live.Id].Spec, "web").ShouldBe("1");
    }

    [Fact]
    public async Task Restore_WhenNothingChanged_ReturnsWhatServes()
    {
        var live = await DeployedAsync(Shop(webTag: "1"));
        var target = Target();
        var snapshot = await target.CaptureAsync(Shop(), Config, "web", Ct);
        _api.Calls.Clear();

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldBe(live.ActiveDeploymentId);
        _api.Calls.ShouldNotContain(c => c.StartsWith("update app", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_OfANewComponent_TakesItOut_AndDeletesAnAppItWasAlone_In()
    {
        var target = Target();
        var snapshot = await target.CaptureAsync(Shop(), Config, "web", Ct);
        await target.ApplyServiceAsync(Shop(), Config, _dir.Path, "web", Ct);

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldBeNull();

        _api.Apps.ShouldBeEmpty();
    }

    [Fact]
    public async Task Restore_OfANewComponent_InAnAppWithOthers_RemovesItAndItsRoutes()
    {
        var web = DoFixtures.Single("web", "ghcr.io/acme/web:1");
        var live = await DeployedAsync(web);
        var target = Target();
        var snapshot = await target.CaptureAsync(Shop(), Config, "api", Ct);
        await target.ApplyServiceAsync(Shop(webTag: "1"), Config, _dir.Path, "api", Ct);

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldNotBeNull();

        var spec = _api.Apps[live.Id].Spec;
        spec["services"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).ShouldBe(["web"]);
        spec["ingress"]!["rules"]!.AsArray().ShouldAllBe(r => r!["component"]!["name"]!.GetValue<string>() == "web");
    }

    [Fact]
    public async Task WithoutAToken_ThereIsNoRollout()
        => (await Target(token: null).GetUnavailableReasonAsync(Config, Ct))!.ShouldStartWith("Set DIGITALOCEAN_ACCESS_TOKEN");
}
