using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Fly.Tests;

/// <summary>
/// Health-gated rollouts on Fly: an app at a time, its revision the Machine config hash, and a
/// rollback that puts each Machine back on the config it had.
/// </summary>
public sealed class FlyRolloutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FlyFixtures.TempDir _dir = new();
    private readonly FakeFlyApi _api = new();

    public void Dispose() => _dir.Dispose();

    private FlyDeploymentTarget Target(string? token = "fm2_test") => new(Substitute.For<IPublisher>(), NullLogger<FlyDeploymentTarget>.Instance)
    {
        ApiFactory = _ => _api,
        GetVariable = name => name == "FLY_API_TOKEN" ? token : null,
        Processes = new FakeProcessRunner(),
        PollInterval = TimeSpan.Zero
    };

    private static readonly EnvironmentConfig Config = FlyFixtures.Config();

    private static AspireManifest Web(string tag) => FlyFixtures.Single("web", $"ghcr.io/acme/web:{tag}");

    private string App => Config is var c ? FlyTargetConfig.From(c).NameOf("web") : "";

    private static string? Hash(FlyMachine m) => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey);

    [Fact]
    public async Task ANewApp_IsDeployed_AndItsMachinesRunTheRevision()
    {
        var target = Target();

        (await target.CaptureAsync(Web("1"), Config, "web", Ct)).Existed.ShouldBeFalse();
        var applied = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        _api.MachinesOf(App).ShouldNotBeEmpty();
        _api.MachinesOf(App).ShouldAllBe(m => Hash(m) == applied.Revision);
        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Fact]
    public async Task AnUpdate_ChangesTheRevision_AndTheSnapshotKeepsTheOldConfigs()
    {
        var target = Target();
        var first = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var second = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);

        snapshot.Existed.ShouldBeTrue();
        snapshot.Revision.ShouldBe(first.Revision);
        snapshot.Data.Keys.ShouldAllBe(k => k.StartsWith("machine:", StringComparison.Ordinal));
        snapshot.Data.Count.ShouldBe(_api.MachinesOf(App).Count);
        second.Revision.ShouldNotBe(first.Revision);
        _api.MachinesOf(App).ShouldAllBe(m => m.Image!.EndsWith("web:2"));
    }

    [Fact]
    public async Task ADeployWhoseMachinesFail_FailsTheApply_AndIsPutBackByIt()
    {
        var target = Target();
        var first = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);
        _api.Fails = (_, config) => (string?)config["image"] is { } image && image.EndsWith("web:2", StringComparison.Ordinal);

        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);

        applied.Success.ShouldBeFalse();
        _api.MachinesOf(App).ShouldAllBe(m => Hash(m) == first.Revision);
    }

    [Fact]
    public async Task Observe_FailsAMachineOnAnotherConfig()
    {
        var target = Target();
        await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        var observed = await target.ObserveAsync(Config, "web", "some-other-config", Ct);

        observed.State.ShouldBe(HealthState.Failed);
        observed.Detail!.ShouldContain("don't run this deploy's config");
    }

    [Fact]
    public async Task Restore_PutsEachMachineBackOnItsConfig()
    {
        var target = Target();
        var first = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);
        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);

        var restoring = await target.RestoreAsync(Config, snapshot, Ct);

        restoring.ShouldBe(first.Revision);
        _api.MachinesOf(App).Count.ShouldBe(snapshot.Data.Count);
        _api.MachinesOf(App).ShouldAllBe(m => m.Image!.EndsWith("web:1"));
        (await target.ObserveAsync(Config, "web", restoring!, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Fact]
    public async Task Restore_StartsAgainWhatTheRolloutReplaced_AndRemovesWhatItAdded()
    {
        var target = Target();
        await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);
        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var old = _api.MachinesOf(App).Select(m => m.Id).ToList();

        // As a blue-green deploy leaves it: new Machines only.
        foreach (var id in old)
        {
            await _api.DestroyMachineAsync(App, id, Ct);
        }

        await _api.CreateMachineAsync(App, new JsonObject
        {
            ["region"] = "ams",
            ["config"] = new JsonObject { ["image"] = "ghcr.io/acme/web:2", ["metadata"] = new JsonObject { [DesiredApp.ConfigKey] = "new" } }
        }, Ct);

        await target.RestoreAsync(Config, snapshot, Ct);

        _api.MachinesOf(App).Count.ShouldBe(old.Count);
        _api.MachinesOf(App).ShouldAllBe(m => m.Image!.EndsWith("web:1"));
    }

    [Fact]
    public async Task Restore_OfANewApp_DeletesIt()
    {
        var target = Target();
        var snapshot = await target.CaptureAsync(Web("1"), Config, "web", Ct);
        await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldBeNull();

        _api.Apps.ShouldNotContainKey(App);
    }

    [Fact]
    public async Task WithoutAToken_ThereIsNoRollout()
        => (await Target(token: null).GetUnavailableReasonAsync(Config, Ct))!.ShouldStartWith("Set FLY_API_TOKEN");
}
