using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>Logs, destroy and prune, rollouts, buckets and domains on apply, PR environments and promote.</summary>
public sealed class RailwayVersion2Tests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RailwayFixtures.TempDir _dir = new();
    private readonly FakeRailwayApi _api = new();
    private readonly List<string> _log = [];
    private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private RailwayDeploymentTarget Target() => new(Substitute.For<IPublisher>(), new ListLogger(_log))
    {
        ApiFactory = _ => _api,
        GetVariable = name => name == "RAILWAY_API_TOKEN" ? RailwayFixtures.Token : null,
        PollInterval = TimeSpan.Zero,
        Now = () => _now += TimeSpan.FromSeconds(1),
        DeploymentStartTimeout = TimeSpan.FromSeconds(30)
    };

    private Task<IReadOnlyList<DeploymentResult>> Apply(EnvironmentConfig? config = null, AspireManifest? manifest = null)
        => Target().ApplyAsync(manifest ?? RailwayFixtures.ShopManifest(), config ?? RailwayFixtures.Config(), _dir.Path, Ct);

    // ── Logs ──────────────────────────────────────────────────────────────────

    private static RailwayLogLine Line(string text, int second, string? severity = "info")
        => new(text, new DateTimeOffset(2026, 12, 5, 11, 0, second, TimeSpan.Zero), severity, "replica-1");

    [Fact]
    public async Task Logs_ReadTheLatestDeployment_WithTail()
    {
        await Apply();
        var deployment = _api.Latest["api"].DeploymentId!;
        _api.Logs[deployment] = [Line("starting", 1), Line("listening on 8080", 2), Line("boom", 3, "error")];

        var lines = await Target().ReadLogsAsync(RailwayFixtures.Config(), new ServiceLogQuery { Service = "api", Tail = 2 }, Ct).ToListAsync(Ct);

        lines.Select(l => (l.Text, l.IsError, l.Instance)).ShouldBe([("listening on 8080", false, "replica-1"), ("boom", true, "replica-1")]);
    }

    [Fact]
    public async Task Logs_Follow_PicksUpNewLinesOnce()
    {
        await Apply();
        var deployment = _api.Latest["api"].DeploymentId!;
        _api.Logs[deployment] = [Line("one", 1)];
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var read = new List<string>();

        try
        {
            await foreach (var line in Target().ReadLogsAsync(RailwayFixtures.Config(), new ServiceLogQuery { Service = "api", Follow = true }, cts.Token))
            {
                read.Add(line.Text);
                if (line.Text == "one")
                {
                    _api.Logs[deployment].Add(Line("two", 2));
                }
                else if (line.Text == "two")
                {
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        read.ShouldBe(["one", "two"]);
    }

    [Fact]
    public async Task Logs_ForAServiceThatIsntThere_SayWhy()
    {
        var ex = await Should.ThrowAsync<ServiceLogsException>(async () =>
            await Target().ReadLogsAsync(RailwayFixtures.Config(), new ServiceLogQuery { Service = "api" }, Ct).ToListAsync(Ct));

        ex.Message.ShouldBe("'api' has no deployment in Railway environment 'prod'. Is it deployed there?");
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListManaged_IsWhatThePartialOwns()
    {
        await Apply();
        _api.AddService("handmade", new JsonObject());

        var managed = await Target().ListManagedAsync(RailwayFixtures.Config(), Ct);

        managed.Select(m => m.Name).Order().ShouldBe(["api", "cache", "catalog", "orders", "pg"]);
        managed.ShouldAllBe(m => m.TargetId == "railway" && m.Environment == "prod");
    }

    [Fact]
    public async Task DeleteService_RemovesAService_ThroughAChangeSet()
    {
        await Apply();
        _api.Applied.Clear();

        await Target().DeleteServiceAsync(RailwayFixtures.Config(), "orders", new DeleteOptions(), Ct);

        var (changeSet, _) = _api.Applied.ShouldHaveSingleItem();
        changeSet["changes"]![0]!["kind"]!.GetValue<string>().ShouldBe("resource.delete");
        changeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldNotContain("service.orders");
        _api.Services.ShouldNotContain(s => s.Name == "orders");
    }

    [Fact]
    public async Task DeleteService_KeepsDatabases_WithoutVolumes()
    {
        await Apply();
        _api.Applied.Clear();

        await Target().DeleteServiceAsync(RailwayFixtures.Config(), "pg", new DeleteOptions(), Ct);
        await Target().DeleteServiceAsync(RailwayFixtures.Config(), "cache", new DeleteOptions { RemoveVolumes = true }, Ct);

        _api.Services.ShouldContain(s => s.Name == "pg");
        _api.Services.ShouldNotContain(s => s.Name == "cache");
        _log.ShouldContain("Kept Railway database pg and its data: pass --volumes to delete it.");
    }

    [Fact]
    public async Task DeleteService_WithVolumes_DeletesTheServicesVolume()
    {
        await Apply(manifest: RailwayFixtures.DataManifest());
        var volume = _api.Volumes.Single(v => v.Name == "mqtt-data").Id;

        await Target().DeleteServiceAsync(RailwayFixtures.Config(), "mqtt", new DeleteOptions { RemoveVolumes = true }, Ct);

        _api.DeletedVolumes.ShouldBe([volume]);
    }

    [Fact]
    public async Task DeleteService_LeavesAServiceItDoesntOwn()
    {
        _api.AddService("handmade", new JsonObject());

        await Target().DeleteServiceAsync(RailwayFixtures.Config(), "handmade", new DeleteOptions { RemoveVolumes = true }, Ct);

        _api.Applied.ShouldBeEmpty();
        _api.Services.ShouldContain(s => s.Name == "handmade");
    }

    [Fact]
    public async Task DescribeKept_MentionsTheData()
    {
        var kept = await Target().DescribeKeptAsync(RailwayFixtures.Config(), new DeleteOptions(), Ct);

        kept.First().ShouldStartWith("Railway databases, buckets and volumes, with their data");
    }

    // ── Rollouts ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rollout_DeploysOneServiceAtATime_AndWatchesItsDeployment()
    {
        await Apply();
        var target = Target();
        var config = RailwayFixtures.Config();
        config.ImageTag = "v1.3.0";
        _api.Applied.Clear();

        var snapshot = await target.CaptureAsync(RailwayFixtures.ShopManifest(), config, "api", Ct);
        var applied = await target.ApplyServiceAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, "api", Ct);
        var health = await target.ObserveAsync(config, "api", applied.Revision!, Ct);

        snapshot.Existed.ShouldBeTrue();
        snapshot.Data["image"].ShouldBe("ghcr.io/acme/api:v1.2.0");
        applied.Success.ShouldBeTrue();
        applied.Revision.ShouldNotBe(snapshot.Revision);
        health.State.ShouldBe(HealthState.Healthy);
        var (changeSet, _) = _api.Applied.ShouldHaveSingleItem();
        changeSet["changes"]!.AsArray().Select(c => c!["address"]!.GetValue<string>()).Distinct().ShouldBe(["service.api"]);
    }

    [Fact]
    public async Task RolloutEngine_DeploysTheShop_ThenFindsNothingToChange()
    {
        var target = Target();
        var config = RailwayFixtures.Config(c => c.Buckets["media"] = new RailwayBucketConfig { Services = ["api"] });
        var request = new Deployify.Core.Rollouts.RolloutRequest
        {
            Target = target,
            Rollout = target,
            Manifest = RailwayFixtures.ShopManifest(),
            Config = config,
            EnvironmentName = "prod",
            OutputDirectory = _dir.Path,
            StateDirectory = _dir.Path,
            Options = new Deployify.Core.Rollouts.RolloutOptions { PollInterval = TimeSpan.Zero, RequiredSuccesses = 1 }
        };

        var result = await new Deployify.Core.Rollouts.RolloutEngine().RunAsync(request, Ct);

        result.Outcome.ShouldBe(Deployify.Core.Rollouts.RolloutOutcome.Succeeded, result.Reason);
        _api.Services.Select(s => s.Name).Order().ShouldBe(["api", "cache", "catalog", "orders", "pg"]);
        _api.ServiceConfig("api")["variables"]!["AWS_ACCESS_KEY_ID"]!["value"]!.GetValue<string>().ShouldBe("key-media");
        _api.Partials!.Keys.Order().ShouldBe(["bucket.media", "database.cache", "database.pg", "service.api", "service.catalog", "service.orders"]);
        (await target.PlanAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, Ct)).IsUpToDate.ShouldBeTrue();
    }

    [Fact]
    public async Task RolloutEngine_RollsBackAServiceThatCrashes()
    {
        await Apply();
        var previous = _api.Latest["api"].DeploymentId!;
        _api.DeploymentStatus = "CRASHED";
        var target = Target();
        var config = RailwayFixtures.Config();
        config.ImageTag = "v1.3.0";

        var result = await new Deployify.Core.Rollouts.RolloutEngine().RunAsync(new Deployify.Core.Rollouts.RolloutRequest
        {
            Target = target,
            Rollout = target,
            Manifest = RailwayFixtures.ShopManifest(),
            Config = config,
            EnvironmentName = "prod",
            OutputDirectory = _dir.Path,
            StateDirectory = _dir.Path,
            Options = new Deployify.Core.Rollouts.RolloutOptions { PollInterval = TimeSpan.Zero, RequiredSuccesses = 1 }
        }, Ct);

        result.Outcome.ShouldNotBe(Deployify.Core.Rollouts.RolloutOutcome.Succeeded);
        _api.Rollbacks.ShouldContain(previous);
    }

    [Fact]
    public async Task Rollout_OfTheFirstService_ClaimsOnlyWhatItCreates()
    {
        var applied = await Target().ApplyServiceAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, "catalog", Ct);

        applied.Success.ShouldBeTrue();
        var (changeSet, _) = _api.Applied.ShouldHaveSingleItem();
        changeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldBe(["service.catalog"]);
        _api.Services.Select(s => s.Name).ShouldBe(["catalog"]);
    }

    [Fact]
    public async Task Observe_AFailedDeploymentWithThePreviousStillServing_IsRevertedByThePlatform()
    {
        await Apply();
        var previous = _api.Latest["api"].DeploymentId!;
        var failed = _api.Deploy("api", "FAILED").DeploymentId!;

        var health = await Target().ObserveAsync(RailwayFixtures.Config(), "api", failed, Ct);

        health.State.ShouldBe(HealthState.RevertedByPlatform);
        health.Revision.ShouldBe(previous);
    }

    [Fact]
    public async Task Observe_ACrash_IsAFailure()
    {
        await Apply();
        _api.SetStatus(_api.Latest["api"].DeploymentId!, "REMOVED");
        var crashed = _api.Deploy("api", "CRASHED").DeploymentId!;

        (await Target().ObserveAsync(RailwayFixtures.Config(), "api", crashed, Ct)).State.ShouldBe(HealthState.Failed);
    }

    [Fact]
    public async Task Restore_RollsBackToTheCapturedDeployment()
    {
        await Apply();
        var target = Target();
        var snapshot = await target.CaptureAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), "api", Ct);
        _api.Deploy("api", "CRASHED");

        var restored = await target.RestoreAsync(RailwayFixtures.Config(), snapshot, Ct);

        _api.Rollbacks.ShouldBe([snapshot.Revision!]);
        restored.ShouldBe(_api.Latest["api"].DeploymentId);
    }

    [Fact]
    public async Task Restore_OfANewService_TakesItsDeploymentOutOfService()
    {
        await Apply();
        var latest = _api.Latest["orders"].DeploymentId!;

        var restored = await Target().RestoreAsync(RailwayFixtures.Config(), new ServiceSnapshot { ServiceName = "orders", Existed = false }, Ct);

        restored.ShouldBeNull();
        _api.Removed.ShouldBe([latest]);
    }

    // ── Buckets and domains on apply ─────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesTheBucket_ThenGivesItsServicesTheCredentials()
    {
        var config = RailwayFixtures.Config(c => c.Buckets["media"] = new RailwayBucketConfig { Region = "ams", Services = ["api"] });

        await Apply(config);

        _api.Applied.Count.ShouldBe(2);
        var variables = _api.ServiceConfig("api")["variables"]!;
        variables["AWS_ACCESS_KEY_ID"]!["value"]!.GetValue<string>().ShouldBe("key-media");
        variables["AWS_BUCKET"]!["value"]!.GetValue<string>().ShouldBe("media-x1y2");

        var plan = await Target().PlanAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, Ct);
        plan.IsUpToDate.ShouldBeTrue(string.Join(", ", plan.ToUpdate));
    }

    [Fact]
    public async Task Apply_AddsCustomDomains_AndSaysWhichDnsRecordsTheyNeed()
    {
        var config = RailwayFixtures.Config(c => c.Services["api"] = new RailwayServiceConfig { CustomDomains = ["shop.example.com"] });

        await Apply(config);

        _log.ShouldContain("api answers at https://shop.example.com once its DNS records are in place: CNAME shop.example.com → x1y2.up.railway.app");
        (await Target().PlanAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, Ct)).IsUpToDate.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_DataApp_ConvergesWithVolumesAndTcpProxies()
    {
        await Apply(manifest: RailwayFixtures.DataManifest());

        _api.ServiceConfig("mqtt")["volumeMounts"]!.ToJsonString().ShouldContain("/mosquitto/data");
        _api.ServiceConfig("mqtt")["networking"]!["tcpProxies"]!.ToJsonString().ShouldBe("""{"1883":{}}""");
        var plan = await Target().PlanAsync(RailwayFixtures.DataManifest(), RailwayFixtures.Config(), _dir.Path, Ct);
        plan.IsUpToDate.ShouldBeTrue(string.Join(", ", plan.ToUpdate));
        plan.Unchanged.Order().ShouldBe(["mongo", "mqtt", "mysql", "web"]);
    }

    // ── PR environments ───────────────────────────────────────────────────────

    private static EnvironmentConfig PreviewConfig()
    {
        var config = RailwayFixtures.Config(c => c.CreateEnvironment = true);
        config.Name = "pr-42";
        config.TargetConfig[RailwayTargetConfig.Key] = System.Text.Json.JsonSerializer.SerializeToElement(
            new RailwayTargetConfig { ProjectId = RailwayFixtures.ProjectId, CreateEnvironment = true });
        return config;
    }

    [Fact]
    public async Task PrEnvironment_IsPlannedBeforeItExists_AndCreatedOnApply()
    {
        var plan = await Target().PlanAsync(RailwayFixtures.ShopManifest(), PreviewConfig(), _dir.Path, Ct);
        plan.ToCreate.Count.ShouldBe(5);
        _api.Environments.ShouldNotContain(e => e.Name == "pr-42");

        await Apply(PreviewConfig());

        _api.Calls.ShouldContain("create environment pr-42");
        _api.Environments.Single(e => e.Name == "pr-42").IsEphemeral.ShouldBeTrue();
        _api.Applied.ShouldHaveSingleItem().ChangeSet["changes"]!.AsArray().Count.ShouldBe(7);
    }

    [Fact]
    public async Task PrEnvironment_IsDeletedByDestroyWithVolumes_AndOnlyThen()
    {
        await Apply(PreviewConfig());
        var id = _api.Environments.Single(e => e.Name == "pr-42").Id;

        (await Target().DestroyEnvironmentAsync(PreviewConfig(), new DeleteOptions(), Ct)).ShouldBeEmpty();
        var lines = await Target().DestroyEnvironmentAsync(PreviewConfig(), new DeleteOptions { RemoveVolumes = true }, Ct);

        _api.DeletedEnvironments.ShouldBe([id]);
        lines.ShouldBe(["Railway environment 'pr-42' (ephemeral, created by Deployify)"]);
    }

    [Fact]
    public async Task APermanentEnvironment_IsNeverDeleted()
    {
        var config = RailwayFixtures.Config(c => c.CreateEnvironment = true);

        await Target().DestroyEnvironmentAsync(config, new DeleteOptions { RemoveVolumes = true }, Ct);

        _api.DeletedEnvironments.ShouldBeEmpty();
    }

    // ── Promote ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task APromotedDigest_IsTheImageRailwayRuns()
    {
        const string digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var config = RailwayFixtures.Config();
        config.PublishedImages.Record("ghcr.io/acme/api", "v1.2.0", digest, DateTimeOffset.UtcNow);

        await Apply(config);

        _api.ServiceConfig("api")["source"]!["image"]!.GetValue<string>().ShouldBe($"ghcr.io/acme/api@{digest}");
    }

    private sealed class ListLogger(List<string> lines) : ILogger<RailwayDeploymentTarget>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => lines.Add(formatter(state, exception));
    }
}
