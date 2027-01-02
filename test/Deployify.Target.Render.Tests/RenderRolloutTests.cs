using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Render.Tests;

/// <summary>
/// Health-gated rollouts on Render: a deploy per service, a failed deploy counts as reverted
/// because the previous one keeps serving, and a rollback goes back to the deploy that served.
/// </summary>
public sealed class RenderRolloutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RenderFixtures.TempDir _dir = new();
    private readonly FakeRenderApi _api = new();

    public void Dispose() => _dir.Dispose();

    private RenderDeploymentTarget Target(string? token = "rnd_test") => new(Substitute.For<IPublisher>(), NullLogger<RenderDeploymentTarget>.Instance)
    {
        ApiFactory = _ => _api,
        GetVariable = name => name == "RENDER_API_KEY" ? token : null,
        PollInterval = TimeSpan.Zero
    };

    private static readonly EnvironmentConfig Config = RenderFixtures.Config();

    private static AspireManifest Web(string tag) => RenderFixtures.Single("web", $"ghcr.io/acme/web:{tag}");

    private RenderService WebService => _api.Services.Values.Single(s => s.Name.EndsWith("-web", StringComparison.Ordinal));

    /// <summary>web deployed with <paramref name="tag"/> and live.</summary>
    private async Task<string> DeployedAsync(string tag)
    {
        await Target().ApplyAsync(Web(tag), Config, _dir.Path, Ct);
        return _api.Deploys.Last(d => d.Value.ServiceId == WebService.Id).Key;
    }

    [Fact]
    public async Task ANewService_IsCreated_AndItsFirstDeployWatched()
    {
        var target = Target();

        (await target.CaptureAsync(Web("1"), Config, "web", Ct)).Existed.ShouldBeFalse();
        var applied = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Progressing);
        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Fact]
    public async Task AnUpdate_IsADeploy_OfThatService()
    {
        var before = await DeployedAsync("1");
        var target = Target();

        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);

        snapshot.Existed.ShouldBeTrue();
        snapshot.Revision.ShouldBe(before);
        applied.Revision.ShouldNotBe(before);
        WebService.ImagePath.ShouldEndWith("web:2");
    }

    [Fact]
    public async Task AServiceThatDidntChange_IsntDeployed_AndTheLiveDeployIsWatched()
    {
        var before = await DeployedAsync("1");
        _api.Calls.Clear();

        var applied = await Target().ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        applied.Revision.ShouldBe(before);
        _api.Calls.ShouldNotContain(c => c.StartsWith("deploy ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailedDeploy_LeavesThePreviousOneLive_WhichCountsAsReverted()
    {
        var before = await DeployedAsync("1");
        var target = Target();
        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.OutcomeOf[applied.Revision!] = "update_failed";

        await target.ObserveAsync(Config, "web", applied.Revision!, Ct);
        var observed = await target.ObserveAsync(Config, "web", applied.Revision!, Ct);

        observed.State.ShouldBe(HealthState.RevertedByPlatform);
        observed.Revision.ShouldBe(before);
    }

    [Fact]
    public async Task AFailedFirstDeploy_Fails()
    {
        var target = Target();
        var applied = await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);
        _api.Finish(applied.Revision!, "build_failed");

        (await target.ObserveAsync(Config, "web", applied.Revision!, Ct)).State.ShouldBe(HealthState.Failed);
    }

    [Fact]
    public async Task Restore_RollsBackToTheDeployThatServed()
    {
        await DeployedAsync("1");
        var target = Target();
        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.Finish(applied.Revision!);

        var rollback = await target.RestoreAsync(Config, snapshot, Ct);

        rollback.ShouldNotBeNull();
        _api.Calls.ShouldContain($"rollback {WebService.Name} to {snapshot.Revision}");
        _api.Deploys[rollback!].Image.ShouldEndWith("web:1");
    }

    [Theory]
    [InlineData("update_failed")]
    [InlineData("canceled")]
    public async Task AfterAFailedDeploy_TheNextApplyDeploysAgain(string outcome)
    {
        var before = await DeployedAsync("1");
        var target = Target();
        var failed = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.Finish(failed.Revision!, outcome);

        var diff = await target.DiffAsync(Web("2"), Config, _dir.Path, Ct);
        var again = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);

        diff.ShouldContain(d => d.ServiceName == "web" && d.Field == "deploy" && d.OldValue!.Contains(outcome));
        again.Success.ShouldBeTrue(again.Error);
        again.Revision.ShouldNotBe(before);
        again.Revision.ShouldNotBe(failed.Revision);
    }

    [Fact]
    public async Task AfterARollback_PlanShowsAChange_AndTheNextApplyDeploysAgain()
    {
        await DeployedAsync("1");
        var target = Target();
        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.Finish(applied.Revision!);
        var rollback = await target.RestoreAsync(Config, snapshot, Ct);
        _api.Finish(rollback!);

        (await target.PlanAsync(Web("2"), Config, _dir.Path, Ct)).ToUpdate.ShouldBe(["web"]);
        var again = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.Finish(again.Revision!);

        again.Revision.ShouldNotBe(rollback);
        (await target.PlanAsync(Web("2"), Config, _dir.Path, Ct)).IsUpToDate.ShouldBeTrue();
    }

    [Fact]
    public async Task GoingBackToAnEarlierImage_IsADeploy()
    {
        await DeployedAsync("1");
        var second = await DeployedAsync("2");

        var applied = await Target().ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        applied.Revision.ShouldNotBe(second);
        _api.Deploys[applied.Revision!].Image.ShouldEndWith("web:1");
    }

    [Fact]
    public async Task Restore_WhenThePreviousDeployStillServes_DoesNothing()
    {
        await DeployedAsync("1");
        var target = Target();
        var snapshot = await target.CaptureAsync(Web("2"), Config, "web", Ct);
        var applied = await target.ApplyServiceAsync(Web("2"), Config, _dir.Path, "web", Ct);
        _api.Finish(applied.Revision!, "update_failed");

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldBe(snapshot.Revision);
        _api.Calls.ShouldNotContain(c => c.StartsWith("rollback", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restore_OfANewService_DeletesIt()
    {
        var target = Target();
        var snapshot = await target.CaptureAsync(Web("1"), Config, "web", Ct);
        await target.ApplyServiceAsync(Web("1"), Config, _dir.Path, "web", Ct);

        (await target.RestoreAsync(Config, snapshot, Ct)).ShouldBeNull();

        _api.Services.Values.ShouldNotContain(s => s.Name.EndsWith("-web", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADatabase_IsHealthy_OnceItExists()
    {
        var target = Target();
        var applied = await target.ApplyServiceAsync(RenderFixtures.ShopManifest(), Config, _dir.Path, "pg", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        (await target.ObserveAsync(Config, "pg", applied.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);
        _api.Calls.ShouldContain(c => c.StartsWith("create postgres", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutAKey_ThereIsNoRollout()
        => (await Target(token: null).GetUnavailableReasonAsync(Config, Ct))!.ShouldStartWith("Set RENDER_API_KEY");
}
