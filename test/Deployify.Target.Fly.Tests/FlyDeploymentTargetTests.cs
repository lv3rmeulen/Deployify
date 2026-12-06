using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ServiceLogs;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Fly.Tests;

public sealed class FlyDeploymentTargetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Owner = "shop-prod";

    private readonly FlyFixtures.TempDir _dir = new();
    private readonly FakeFlyApi _api = new();
    private readonly FakeProcessRunner _processes = new();
    private readonly RecordingLogger _log = new();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();

    public void Dispose() => _dir.Dispose();

    private FlyDeploymentTarget Target(string? token = "fm2_test") => new(_publisher, _log)
    {
        ApiFactory = _ => _api,
        GetVariable = name => name == "FLY_API_TOKEN" ? token : null,
        Processes = _processes,
        PollInterval = TimeSpan.Zero,
        LogPollInterval = TimeSpan.FromMilliseconds(10)
    };

    private Task<IReadOnlyList<DeploymentResult>> Apply(EnvironmentConfig? config = null, AspireManifest? manifest = null)
        => Target().ApplyAsync(manifest ?? FlyFixtures.ShopManifest(), config ?? FlyFixtures.Config(), _dir.Path, Ct);

    private Task<PlanResult> Plan(EnvironmentConfig? config = null, AspireManifest? manifest = null)
        => Target().PlanAsync(manifest ?? FlyFixtures.ShopManifest(), config ?? FlyFixtures.Config(), _dir.Path, Ct);

    private static EnvironmentConfig Web(Action<FlyTargetConfig>? configure = null) => FlyFixtures.Config(c =>
    {
        c.Services["web"] = new FlyServiceConfig { Instances = 2 };
        configure?.Invoke(c);
    });

    private Task<IReadOnlyList<DeploymentResult>> ApplyWeb(EnvironmentConfig config, string image = "ghcr.io/acme/web:1.0", string? volume = null)
        => Apply(config, FlyFixtures.Single(image: image, volumeTarget: volume));

    // ── Ping ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ping_WithoutAToken_SaysHowToCreateOne()
    {
        var (ok, error) = await Target(token: null).PingAsync(FlyFixtures.Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldStartWith("Set FLY_API_TOKEN");
        error.ShouldContain("fly tokens create org -o acme");
    }

    [Theory]
    [InlineData("fm2_abc", "FlyV1 fm2_abc")]
    [InlineData("FlyV1 fm2_abc,fm2_def", "FlyV1 fm2_abc,fm2_def")]
    [InlineData("old-personal-token", "Bearer old-personal-token")]
    public void Tokens_GetTheirScheme(string token, string header)
    {
        FlyApi.AuthorizationHeader(token).ShouldBe(header);
        FlyApi.BareToken(header).ShouldBe(token.Replace("FlyV1 ", ""));
    }

    // ── Plan ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plan_ForAnEmptyOrganization_CreatesEverything_AndChangesNothing()
    {
        var plan = await Plan();

        plan.ToCreate.ShouldBe(["cache", "catalog", "search", "api", "orders", "pg"], ignoreOrder: true);
        plan.ToUpdate.ShouldBeEmpty();
        _api.Calls.ShouldBeEmpty();
        _log.Lines.ShouldContain(l => l.Contains("Apply will create Managed Postgres 17 (basic, ams) 'shop-prod-pg'"));
    }

    [Fact]
    public async Task Plan_AfterApply_IsUpToDate()
    {
        (await Apply()).ShouldAllBe(r => r.Success);

        var diff = await Target().DiffAsync(FlyFixtures.ShopManifest(), FlyFixtures.Config(), _dir.Path, Ct);
        diff.Where(d => d.Kind != DiffKind.Unchanged).ShouldBeEmpty(string.Join("; ", diff.Select(d => $"{d.ServiceName} {d.Kind} {d.Field} {d.OldValue} -> {d.NewValue}")));
        var plan = await Plan();

        plan.ToCreate.ShouldBeEmpty();
        plan.ToUpdate.ShouldBeEmpty();
        plan.ToDelete.ShouldBeEmpty();
    }

    [Fact]
    public async Task Plan_ShowsAChangedSecret_Masked()
    {
        await Apply();
        var config = FlyFixtures.Config(environment: e => e.Parameters["api-key"] = "a-new-key");

        var diff = await Target().DiffAsync(FlyFixtures.ShopManifest(), config, _dir.Path, Ct);

        var entry = diff.Single(d => d.ServiceName == "api" && d.Field == "secret.API_KEY");
        entry.OldValue.ShouldBe("(secret)");
        entry.NewValue.ShouldBe("(secret, changed)");
        diff.ShouldNotContain(d => (d.NewValue ?? "").Contains("a-new-key"));
    }

    [Fact]
    public async Task Plan_ShowsAMachineSizeChange()
    {
        await Apply();

        var diff = await Target().DiffAsync(FlyFixtures.ShopManifest(), FlyFixtures.Config(c => c.DefaultMemoryMb = 1024), _dir.Path, Ct);

        diff.ShouldContain(d => d.ServiceName == "api" && d.Field == "vm" && d.NewValue == "shared-cpu-1x 1024 MB");
    }

    [Fact]
    public async Task Plan_RefusesAnAppItDidntCreate_UnlessAdopted()
    {
        _api.AddApp("shop-prod-api");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan());

        ex.Message.ShouldContain("an app named 'shop-prod-api' already exists in acme, and Deployify didn't create it");
        (await Plan(FlyFixtures.Config(c => c.Adopt = ["api"]))).ToUpdate.ShouldContain("api");
    }

    [Fact]
    public async Task Plan_RefusesAnAppOfAnotherEnvironment()
    {
        _api.AddApp("shop-prod-api", owner: "shop-prod-old");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan(FlyFixtures.Config(c => c.Adopt = ["api"])));

        ex.Message.ShouldContain("belongs to another Deployify environment (shop-prod-old)");
    }

    [Fact]
    public async Task Plan_RefusesANameTakenOutsideTheOrganization()
    {
        _api.TakenElsewhere.Add("shop-prod-orders");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan());

        ex.Message.ShouldContain("'shop-prod-orders' is taken outside acme (Fly app names are global)");
    }

    [Fact]
    public async Task Plan_ShowsAnAppTheAppHostNoLongerHas_AsRemoved_ButNotSomeoneElses()
    {
        _api.AddApp("shop-prod-legacy", owner: Owner);
        _api.AddApp("shop-prod-handmade");

        var plan = await Plan();

        plan.ToDelete.ShouldBe(["legacy"]);
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesTheClusterFirst_ThenTheApps_WithTheirAddressesAndMarker()
    {
        var results = await Apply();

        results.ShouldAllBe(r => r.Success);
        _api.Calls.First().ShouldBe("create postgres shop-prod-pg basic ams");
        _api.Calls.ShouldContain("create database shop-prod-pg appdb");
        _api.Apps.Keys.ShouldBe(["shop-prod-cache", "shop-prod-catalog", "shop-prod-search", "shop-prod-api", "shop-prod-orders"], ignoreOrder: true);
        _api.Secrets.Values.ShouldAllBe(s => s[FlyDiff.OwnerSecret] == Owner);
        _api.Ips["shop-prod-api"].Select(i => i.Type).ShouldBe(["private_v6", "shared_v4", "v6"]);
        _api.Ips["shop-prod-catalog"].Select(i => i.Type).ShouldBe(["private_v6"]);
        _api.Ips.ShouldNotContainKey("shop-prod-orders");
        _api.Attachments.Values.Single().ShouldBe(["shop-prod-api", "shop-prod-orders"], ignoreOrder: true);
    }

    [Fact]
    public async Task Apply_GivesAppsTheClustersRealConnection_AsSecrets()
    {
        await Apply();

        var cluster = _api.Postgres.Values.Single();
        _api.Secrets["shop-prod-api"]["ConnectionStrings__appdb"].ShouldBe(
            $"Host=direct.{cluster.Id}.flympg.net;Port=5432;Username=fly-user;Password=pw-{cluster.Id};Database=appdb");
        _api.MachinesOf("shop-prod-api").Single().Config!["env"]!["CATALOG_HTTP"]!.GetValue<string>()
            .ShouldBe("http://shop-prod-catalog.flycast:9000");
    }

    [Fact]
    public async Task Apply_WaitsForANewCluster()
    {
        _api.CreatingPolls = 3;

        (await Apply()).ShouldAllBe(r => r.Success);

        _api.Postgres.Values.Single().IsReady.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_CopiesBuiltImagesIntoFlysRegistry_SignedInWithTheToken()
    {
        var config = FlyFixtures.Config();
        config.PublishedImages.Record("ghcr.io/acme/api", "v1.2.0", "sha256:abababababababababababababababababababababababababababababababab", DateTimeOffset.UnixEpoch);
        var copied = false;
        _processes.When(spec => spec.Args.Contains("copy"), _ => { copied = true; return new ProcessResult(0, "", ""); });
        _processes.When(spec => spec.Args.Contains("manifest") && spec.Args.Any(a => a.StartsWith("registry.fly.io/", StringComparison.Ordinal)),
            _ => copied ? new ProcessResult(0, "{}", "") : new ProcessResult(1, "", "MANIFEST_UNKNOWN"));

        await Apply(config);

        var login = _processes.Single("auth", "login", "registry.fly.io");
        login.Stdin.ShouldBe("fm2_test");
        login.Sensitive.ShouldBeTrue();
        _processes.Single("copy", "ghcr.io/acme/api@sha256:abababababababababababababababababababababababababababababababab", "registry.fly.io/shop-prod-api:v1.2.0");
        _api.MachinesOf("shop-prod-api").Single().Image.ShouldBe("registry.fly.io/shop-prod-api@sha256:abababababababababababababababababababababababababababababababab");
    }

    [Fact]
    public async Task Apply_Twice_ChangesNothing()
    {
        await Apply();
        _api.Calls.Clear();

        (await Apply()).ShouldAllBe(r => r.Success);

        _api.Calls.ShouldBeEmpty();
        _log.Lines.ShouldContain("'shop-prod-api' is up to date.");
    }

    [Fact]
    public async Task Apply_GivesAVolumeToEachMachine()
    {
        await Apply(FlyFixtures.Config(c => c.Services["search"] = new FlyServiceConfig { Instances = 2, VolumeSizeGB = 5 }));

        var machines = _api.MachinesOf("shop-prod-search");
        machines.Count.ShouldBe(2);
        machines.Select(m => m.MountedVolume).Distinct().Count().ShouldBe(2);
        _api.Volumes["shop-prod-search"].ShouldAllBe(v => v.SizeGB == 5 && v.AttachedMachineId != null);
    }

    [Fact]
    public async Task Apply_GrowsAVolume_ButNeverShrinksOne()
    {
        await Apply();
        await Apply(FlyFixtures.Config(c => c.Services["search"] = new FlyServiceConfig { VolumeSizeGB = 10 }));

        _api.Volumes["shop-prod-search"].Single().SizeGB.ShouldBe(10);
        _api.Calls.ShouldContain(c => c.StartsWith("extend volume shop-prod-search"));

        await Apply();
        _log.Lines.ShouldContain(l => l.Contains("Fly volumes can't shrink"));
    }

    [Fact]
    public async Task Apply_AddsCustomDomainCertificates()
    {
        await Apply(FlyFixtures.Config(c => c.Services["api"] = new FlyServiceConfig { CustomDomains = ["shop.example.com"] }));

        _api.Certificates["shop-prod-api"].Single().Hostname.ShouldBe("shop.example.com");
    }

    [Fact]
    public async Task Apply_AChangedSecret_RestartsTheMachinesWithTheNewSecretsVersion()
    {
        await Apply();
        _api.MachineBodies.Clear();

        await Apply(FlyFixtures.Config(environment: e => e.Parameters["api-key"] = "a-new-key"));

        _api.Secrets["shop-prod-api"]["API_KEY"].ShouldBe("a-new-key");
        var update = _api.MachineBodies.Single(b => b.App == "shop-prod-api");
        update.MachineId.ShouldNotBeNull();
        update.Body["min_secrets_version"]!.GetValue<ulong>().ShouldBe(_api.SecretVersions["shop-prod-api"]);
        _api.MachineBodies.ShouldNotContain(b => b.App == "shop-prod-catalog");
    }

    [Fact]
    public async Task Apply_DeletesSecretsTheAppHostNoLongerSets_ButKeepsTheMarker()
    {
        await Apply();
        _api.Secrets["shop-prod-api"]["SET_BY_HAND"] = "x";

        await Apply();

        _api.Secrets["shop-prod-api"].ShouldNotContainKey("SET_BY_HAND");
        _api.Secrets["shop-prod-api"].ShouldContainKey(FlyDiff.OwnerSecret);
    }

    // ── Strategies ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rolling_UpdatesOneMachineAtATime()
    {
        await ApplyWeb(Web());
        _api.Calls.Clear();

        var results = await ApplyWeb(Web(), image: "ghcr.io/acme/web:2.0");

        results.Single().Success.ShouldBeTrue();
        _api.Calls.Count(c => c.StartsWith("update machine shop-prod-web")).ShouldBe(2);
        _api.MachinesOf("shop-prod-web").ShouldAllBe(m => m.Image == "ghcr.io/acme/web:2.0");
    }

    [Fact]
    public async Task Rolling_PutsUpdatedMachinesBack_WhenOneFails()
    {
        await ApplyWeb(Web());
        _api.Fails = (_, config) => config["image"]!.GetValue<string>().EndsWith(":2.0");

        var result = (await ApplyWeb(Web(), image: "ghcr.io/acme/web:2.0")).Single();

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("stopped with exit code 1");
        _api.Calls.Count(c => c.StartsWith("update machine")).ShouldBe(2); // the failed update, then its revert
        _api.MachinesOf("shop-prod-web").ShouldAllBe(m => m.Image == "ghcr.io/acme/web:1.0");
    }

    [Fact]
    public async Task Canary_TriesOneExtraMachineFirst_AndChangesNothingWhenItFails()
    {
        var config = Web(c => c.Strategy = FlyUpdateStrategy.Canary);
        await ApplyWeb(config);
        _api.Fails = (_, cfg) => cfg["image"]!.GetValue<string>().EndsWith(":2.0");
        _api.Calls.Clear();

        var result = (await ApplyWeb(config, image: "ghcr.io/acme/web:2.0")).Single();

        result.Success.ShouldBeFalse();
        result.Error!.ShouldStartWith("the canary failed, so no Machine was changed");
        _api.Calls.ShouldContain("create machine shop-prod-web ams (canary)");
        _api.Calls.ShouldNotContain(c => c.StartsWith("update machine"));
        _api.MachinesOf("shop-prod-web").Count.ShouldBe(2);
    }

    [Fact]
    public async Task Canary_ThenRolls_WhenTheCanaryIsHealthy()
    {
        var config = Web(c => c.Strategy = FlyUpdateStrategy.Canary);
        await ApplyWeb(config);

        (await ApplyWeb(config, image: "ghcr.io/acme/web:2.0")).Single().Success.ShouldBeTrue();

        _api.MachinesOf("shop-prod-web").Count.ShouldBe(2);
        _api.MachinesOf("shop-prod-web").ShouldAllBe(m => m.Image == "ghcr.io/acme/web:2.0");
    }

    [Fact]
    public async Task BlueGreen_StartsANewSet_ThenRemovesTheOldOne()
    {
        var config = Web(c => c.Strategy = FlyUpdateStrategy.BlueGreen);
        await ApplyWeb(config);
        var blue = _api.MachinesOf("shop-prod-web").Select(m => m.Id).ToList();

        (await ApplyWeb(config, image: "ghcr.io/acme/web:2.0")).Single().Success.ShouldBeTrue();

        var green = _api.MachinesOf("shop-prod-web");
        green.Count.ShouldBe(2);
        green.ShouldAllBe(m => !blue.Contains(m.Id) && m.Image == "ghcr.io/acme/web:2.0");
    }

    [Fact]
    public async Task BlueGreen_KeepsTheOldSet_WhenANewMachineFails()
    {
        var config = Web(c => c.Strategy = FlyUpdateStrategy.BlueGreen);
        await ApplyWeb(config);
        var blue = _api.MachinesOf("shop-prod-web").Select(m => m.Id).ToList();
        _api.Fails = (_, cfg) => cfg["image"]!.GetValue<string>().EndsWith(":2.0");

        var result = (await ApplyWeb(config, image: "ghcr.io/acme/web:2.0")).Single();

        result.Success.ShouldBeFalse();
        result.Error!.ShouldStartWith("a new Machine failed, so the old ones keep serving");
        _api.MachinesOf("shop-prod-web").Select(m => m.Id).ShouldBe(blue);
    }

    [Fact]
    public async Task Scaling_AddsAndRemovesMachines_AndMovesRegions()
    {
        await ApplyWeb(Web());

        await ApplyWeb(Web(c => c.Services["web"] = new FlyServiceConfig { Instances = 3, Regions = ["ams", "iad"] }));
        _api.MachinesOf("shop-prod-web").GroupBy(m => m.Region).ToDictionary(g => g.Key, g => g.Count())
            .ShouldBe(new Dictionary<string, int> { ["ams"] = 2, ["iad"] = 1 });

        await ApplyWeb(Web(c => c.Services["web"] = new FlyServiceConfig { Instances = 1, Regions = ["iad"] }));
        _api.MachinesOf("shop-prod-web").Single().Region.ShouldBe("iad");
    }

    [Fact]
    public async Task AFailingHealthCheck_FailsTheDeploy_WithTheChecksOutput()
    {
        var config = Web(c => c.Services["web"] = new FlyServiceConfig { HealthCheckPath = "/health" });
        _api.Fails = (_, _) => true;

        var result = (await ApplyWeb(config)).Single();

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("deployify logs web");
    }

    // ── Release command ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheReleaseCommand_RunsBeforeAnyMachineChanges_AndIsCleanedUp()
    {
        var config = Web(c => c.Services["web"] = new FlyServiceConfig { ReleaseCommand = "./migrate up" });

        (await ApplyWeb(config)).Single().Success.ShouldBeTrue();

        var release = _api.Calls.FindIndex(c => c == "create machine shop-prod-web ams (release)");
        release.ShouldBeGreaterThanOrEqualTo(0);
        _api.Calls.FindIndex(c => c == "create machine shop-prod-web ams").ShouldBeGreaterThan(release);
        _api.MachinesOf("shop-prod-web").ShouldNotContain(m => m.Metadata.ContainsKey(DesiredApp.RoleKey));
    }

    [Fact]
    public async Task AFailedReleaseCommand_ChangesNoMachine()
    {
        var config = Web(c => c.Services["web"] = new FlyServiceConfig { Instances = 2, ReleaseCommand = "./migrate up" });
        await ApplyWeb(config);
        _api.ReleaseExitCode = 3;
        _api.Calls.Clear();

        var result = (await ApplyWeb(config, image: "ghcr.io/acme/web:2.0")).Single();

        result.Success.ShouldBeFalse();
        result.Error!.ShouldStartWith("the release command exited with code 3");
        _api.Calls.ShouldNotContain(c => c.StartsWith("update machine"));
    }

    // ── Destroy and prune ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListManaged_IsTheAppsThisEnvironmentCreated()
    {
        await Apply();
        _api.AddApp("shop-prod-handmade");
        _api.AddApp("shop-prod-eu-api", owner: "shop-prod-eu");

        var managed = await Target().ListManagedAsync(FlyFixtures.Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["cache", "catalog", "search", "api", "orders"], ignoreOrder: true);
    }

    [Fact]
    public async Task DeleteService_DeletesTheApp()
    {
        await Apply();

        await Target().DeleteServiceAsync(FlyFixtures.Config(), "search", new DeleteOptions(), Ct);

        _api.Apps.ShouldNotContainKey("shop-prod-search");
        _api.Calls.ShouldContain("delete app shop-prod-search");
    }

    [Fact]
    public async Task DestroyEnvironment_DeletesClustersOnlyWithVolumes_AndNotAnotherEnvironmentsCluster()
    {
        await Apply();
        var other = await _api.CreatePostgresAsync(new JsonObject { ["name"] = "shop-prod-eu-pg", ["org_slug"] = "acme" }, Ct);
        _api.AddApp("shop-prod-eu-api", owner: "shop-prod-eu");
        await _api.AttachPostgresAsync(other.Id, "shop-prod-eu-api", Ct);

        (await Target().DestroyEnvironmentAsync(FlyFixtures.Config(), new DeleteOptions(), Ct)).ShouldBeEmpty();
        var lines = await Target().DestroyEnvironmentAsync(FlyFixtures.Config(), new DeleteOptions { RemoveVolumes = true }, Ct);

        lines.ShouldBe(["Managed Postgres 'shop-prod-pg' and all its data"]);
        _api.Postgres.Values.Single().Name.ShouldBe("shop-prod-eu-pg");
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Publish_RefusesFlysRegistryAsTheContainerRegistry()
    {
        var config = FlyFixtures.Config(environment: e => e.ContainerRegistry = "registry.fly.io");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Target().PublishAsync(FlyFixtures.ShopManifest(), config, ".", Ct));

        ex.Message.ShouldContain("can't be registry.fly.io");
        await _publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!, default!, default!, Ct);
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Logs_TailsTheAppsLines_AndFollowsNewOnes()
    {
        await Apply();
        var t = DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        _api.Logs.AddRange([
            new FlyLogEntry(t, "starting", "info", "m1", "ams"),
            new FlyLogEntry(t.AddSeconds(1), "listening", "info", "m1", "ams"),
            new FlyLogEntry(t.AddSeconds(2), "boom", "error", "m1", "ams")
        ]);

        var lines = new List<ServiceLogLine>();
        await foreach (var line in Target().ReadLogsAsync(FlyFixtures.Config(), new ServiceLogQuery { Service = "api", Tail = 2 }, Ct))
        {
            lines.Add(line);
        }

        lines.Select(l => l.Text).ShouldBe(["listening", "boom"]);
        lines[1].IsError.ShouldBeTrue();
        lines[1].Instance.ShouldBe("m1 (ams)");
    }

    [Fact]
    public async Task Logs_ForAnAppThatIsntDeployed_SaysSo()
    {
        var ex = await Should.ThrowAsync<ServiceLogsException>(async () =>
        {
            await foreach (var _ in Target().ReadLogsAsync(FlyFixtures.Config(), new ServiceLogQuery { Service = "api" }, Ct))
            {
            }
        });

        ex.Message.ShouldContain("There is no Fly app 'shop-prod-api'");
    }

    private sealed class RecordingLogger : ILogger<FlyDeploymentTarget>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
