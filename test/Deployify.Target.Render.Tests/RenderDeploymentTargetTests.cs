using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Render.Tests;

public sealed class RenderDeploymentTargetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RenderFixtures.TempDir _dir = new();
    private readonly FakeRenderApi _api = new();
    private readonly RecordingLogger _log = new();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();

    public void Dispose() => _dir.Dispose();

    private RenderDeploymentTarget Target(string? token = "rnd_test", Dictionary<string, string>? variables = null) => new(_publisher, _log)
    {
        ApiFactory = _ => _api,
        GetVariable = name => name == "RENDER_API_KEY" ? token : variables?.GetValueOrDefault(name),
        PollInterval = TimeSpan.Zero,
        LogPollInterval = TimeSpan.FromMilliseconds(10)
    };

    private Task<IReadOnlyList<DeploymentResult>> Apply(EnvironmentConfig? config = null, AspireManifest? manifest = null)
        => Target().ApplyAsync(manifest ?? RenderFixtures.ShopManifest(), config ?? RenderFixtures.Config(), _dir.Path, Ct);

    private RenderService Service(string resource) => _api.Services.Values.Single(s => s.Name == "shop-prod-" + resource);

    // ── Ping ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ping_WithoutAKey_SaysWhichVariableToSet()
    {
        var (ok, error) = await Target(token: null).PingAsync(RenderFixtures.Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldStartWith("Set RENDER_API_KEY");
    }

    [Fact]
    public async Task Ping_WithSeveralWorkspaces_AsksForOwnerId()
    {
        _api.Owners.Add(new RenderOwner("tea-other", "Other"));

        var (ok, error) = await Target().PingAsync(RenderFixtures.Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldContain("OwnerId");
        error!.ShouldContain("tea-other (Other)");
        (await Target().PingAsync(RenderFixtures.Config(c => c.OwnerId = "tea-acme"), Ct)).Ok.ShouldBeTrue();
    }

    // ── Plan ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plan_ForANewEnvironment_CreatesEverything_AndChangesNothing()
    {
        var plan = await Target().PlanAsync(RenderFixtures.ShopManifest(), RenderFixtures.Config(), _dir.Path, Ct);

        plan.ToCreate.ShouldBe(["catalog", "search", "api", "orders", "pg", "cache"], ignoreOrder: true);
        plan.ToUpdate.ShouldBeEmpty();
        _api.Calls.ShouldBeEmpty();
        _log.Lines.ShouldContain(l => l.Contains("will create Render environment 'prod' in project 'shop'"));
    }

    [Fact]
    public async Task Plan_AfterApply_IsUpToDate()
    {
        await Apply();

        var plan = await Target().PlanAsync(RenderFixtures.ShopManifest(), RenderFixtures.Config(), _dir.Path, Ct);

        plan.IsUpToDate.ShouldBeTrue(string.Join(", ", plan.ToUpdate.Concat(plan.ToCreate)));
    }

    [Fact]
    public async Task Plan_SeesAChangedSecret_WithoutShowingIt()
    {
        await Apply();
        var config = RenderFixtures.Config();
        config.Parameters["api-key"] = "a-new-key";

        var diff = await Target().DiffAsync(RenderFixtures.ShopManifest(), config, _dir.Path, Ct);

        var change = diff.Where(d => d.Kind == DiffKind.Changed).ShouldHaveSingleItem();
        change.ServiceName.ShouldBe("api");
        change.Field.ShouldBe("env.API_KEY");
        change.OldValue.ShouldBe("(secret)");
        change.NewValue.ShouldBe("(secret, changed)");
    }

    [Fact]
    public async Task Plan_ReportsServicesTheAppHostDropped()
    {
        await Apply();

        var plan = await Target().PlanAsync(RenderFixtures.Single("api", "docker.io/library/nginx:1"), RenderFixtures.Config(), _dir.Path, Ct);

        plan.ToDelete.ShouldBe(["catalog", "search", "orders"], ignoreOrder: true);
    }

    [Fact]
    public async Task Plan_RefusesAServiceNameTakenOutsideTheEnvironment()
    {
        _api.AddService("shop-prod-api", "web_service", environmentId: null);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target().PlanAsync(RenderFixtures.ShopManifest(), RenderFixtures.Config(), _dir.Path, Ct));

        ex.Message.ShouldContain("'shop-prod-api' already exists outside shop/prod");
        ex.Message.ShouldContain("Adopt");
    }

    [Fact]
    public async Task Plan_RefusesToTurnAServiceIntoAnotherType()
    {
        await Apply();
        var config = RenderFixtures.Config(c => c.Services["catalog"] = new RenderServiceConfig { Type = RenderServiceType.Web });

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target().PlanAsync(RenderFixtures.ShopManifest(), config, _dir.Path, Ct));

        ex.Message.ShouldContain("Render can't change it into a web_service");
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesTheEnvironmentAndDatabasesFirst_ThenServicesAfterWhatTheyUse()
    {
        var results = await Apply();

        results.ShouldAllBe(r => r.Success, string.Join("; ", results.Select(r => r.Error)));
        var creates = _api.Calls.Where(c => c.StartsWith("create", StringComparison.Ordinal)).ToList();
        creates.ShouldBe(
        [
            "create project shop/prod",
            "create postgres shop-prod-pg",
            "create key value shop-prod-cache",
            "create service shop-prod-catalog",
            "create service shop-prod-search",
            "create service shop-prod-api",
            "create service shop-prod-orders"
        ]);
        _api.Services.Values.ShouldAllBe(s => s.EnvironmentId == _api.Environments.Values.Single().Id);
    }

    [Fact]
    public async Task Apply_GivesServicesTheRealHostnamesAndConnections()
    {
        await Apply();

        var env = _api.EnvVars[Service("api").Id];
        env["CATALOG_HTTP"].ShouldBe($"http://{Service("catalog").Slug}:9000");
        env["ConnectionStrings__cache"].ShouldMatch(@"^red-\d+:6379$");
        env["ConnectionStrings__appdb"].ShouldMatch(@"^Host=dpg-\d+-a;Port=5432;Username=appdb_user;Password=pg/pass-dpg-\d+;Database=appdb$");
        env["API_KEY"].ShouldBe(RenderFixtures.ApiKey);
    }

    [Fact]
    public async Task Apply_Twice_DeploysNothingTheSecondTime()
    {
        await Apply();
        _api.Calls.Clear();

        var results = await Apply();

        results.ShouldAllBe(r => r.Success);
        _api.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_WithANewImageTag_DeploysThatImage()
    {
        await Apply();
        _api.Calls.Clear();
        var config = RenderFixtures.Config();
        config.ImageTag = "v1.3.0";

        await Apply(config);

        _api.Calls.ShouldContain("deploy shop-prod-api ghcr.io/acme/api:v1.3.0");
        _api.Calls.ShouldContain("deploy shop-prod-orders ghcr.io/acme/orders:v1.3.0");
        _api.Calls.ShouldNotContain(c => c.StartsWith("deploy shop-prod-catalog", StringComparison.Ordinal));
        _api.Calls.ShouldNotContain(c => c.StartsWith("set env", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Apply_ScalesAndChangesPlans()
    {
        await Apply();
        _api.Calls.Clear();
        var config = RenderFixtures.Config(c => c.Services["api"] = new RenderServiceConfig { Instances = 3, Plan = "standard", HealthCheckPath = "/health" });

        await Apply(config);

        _api.Calls.ShouldContain("scale shop-prod-api 3");
        _api.Calls.ShouldContain("update service shop-prod-api");
        Service("api").Plan.ShouldBe("standard");
        Service("api").HealthCheckPath.ShouldBe("/health");
    }

    [Fact]
    public async Task Apply_ClearsAHealthCheckPathTheConfigNoLongerHas()
    {
        await Apply(RenderFixtures.Config(c => c.Services["api"] = new RenderServiceConfig { HealthCheckPath = "/health" }));

        await Apply();

        Service("api").HealthCheckPath.ShouldBeNull();
        (await Target().PlanAsync(RenderFixtures.ShopManifest(), RenderFixtures.Config(), _dir.Path, Ct)).IsUpToDate.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_WaitsForANewDatabase()
    {
        _api.CreatingPolls = 3;

        (await Apply()).ShouldAllBe(r => r.Success);

        _api.Datastores.Values.ShouldAllBe(d => d.IsAvailable);
    }

    [Fact]
    public async Task Apply_ReportsAFailedDeploy()
    {
        _api.DeployOutcome = "update_failed";

        var results = await Apply();

        var api = results.Single(r => r.ServiceName == "api");
        api.Success.ShouldBeFalse();
        api.Error!.ShouldContain("update_failed");
        api.Error!.ShouldContain("deployify logs api");
    }

    [Fact]
    public async Task Apply_AdoptsAServiceListedInAdopt()
    {
        var existing = _api.AddService("shop-prod-catalog", "private_service", environmentId: null);
        var config = RenderFixtures.Config(c => c.Adopt = ["catalog"]);

        (await Apply(config)).ShouldAllBe(r => r.Success);

        _api.Calls.ShouldContain($"move {existing.Id}");
        _api.Calls.ShouldNotContain("create service shop-prod-catalog");
        _api.Services[existing.Id].ImagePath.ShouldBe("ghcr.io/acme/catalog:2.1");
    }

    [Fact]
    public async Task Apply_KeepsARegistryCredential_ForTheImagesItBuilds()
    {
        var config = RenderFixtures.Config(c => c.RegistryCredentialsVariable = "GHCR_PULL");

        await Target(variables: new() { ["GHCR_PULL"] = "acme-bot:ghp_secret" })
            .ApplyAsync(RenderFixtures.ShopManifest(), config, _dir.Path, Ct);

        _api.Calls.ShouldContain("create credential shop-prod-registry GITHUB acme-bot");
        var credential = _api.Credentials.Values.Single().Id;
        Service("api").RegistryCredentialId.ShouldBe(credential);
        Service("catalog").RegistryCredentialId.ShouldBe(credential);
        // A Docker Hub image doesn't get a GHCR credential.
        Service("search").RegistryCredentialId.ShouldBeNull();
    }

    [Fact]
    public async Task Apply_AddsCustomDomainsOnce()
    {
        var config = RenderFixtures.Config(c => c.Services["api"] = new RenderServiceConfig { CustomDomains = ["shop.example.com"] });

        await Apply(config);
        await Apply(config);

        _api.Calls.Count(c => c == "add domain shop.example.com").ShouldBe(1);
    }

    [Fact]
    public async Task Apply_WhenServicesCallEachOther_GivesTheFirstOneTheOthersRealHostname()
    {
        var manifest = new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["a"] = Http("b"),
                ["b"] = Http("a")
            }
        };

        (await Apply(manifest: manifest)).ShouldAllBe(r => r.Success);

        _api.EnvVars[Service("a").Id]["PEER"].ShouldBe($"http://{Service("b").Slug}:8080");
        _api.EnvVars[Service("b").Id]["PEER"].ShouldBe($"http://{Service("a").Slug}:8080");

        static AspireResource Http(string peer) => new()
        {
            Type = "container.v1",
            Image = "docker.io/library/nginx:1",
            Env = new Dictionary<string, string> { ["PEER"] = "{" + peer + ".bindings.http.url}" },
            Bindings = new Dictionary<string, AspireBinding> { ["http"] = new() { Scheme = "http", Protocol = "tcp", ContainerPort = 8080 } }
        };
    }

    [Fact]
    public async Task Apply_WithCreateProjectOff_StopsWhenTheEnvironmentIsMissing()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply(RenderFixtures.Config(c => c.CreateProject = false)));

        ex.Message.ShouldContain("CreateProject is false");
        _api.Calls.ShouldBeEmpty();
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Publish_NeedsAContainerRegistry_ForBuiltImages()
    {
        var config = RenderFixtures.Config();
        config.ContainerRegistry = null;

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target().PublishAsync(RenderFixtures.ShopManifest(), config, _dir.Path, Ct));

        ex.Message.ShouldContain("ContainerRegistry");
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListManaged_IsWhatIsInTheEnvironment_ByResourceName()
    {
        await Apply();
        _api.AddService("someone-elses", "web_service", environmentId: null);

        var managed = await Target().ListManagedAsync(RenderFixtures.Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["catalog", "search", "api", "orders"], ignoreOrder: true);
    }

    [Fact]
    public async Task DeleteService_DeletesOnlyThatService_AndIsSafeToRepeat()
    {
        await Apply();
        var target = Target();

        await target.DeleteServiceAsync(RenderFixtures.Config(), "orders", new DeleteOptions(), Ct);
        await target.DeleteServiceAsync(RenderFixtures.Config(), "orders", new DeleteOptions(), Ct);

        _api.Calls.Count(c => c == "delete service shop-prod-orders").ShouldBe(1);
        _api.Services.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Destroy_KeepsDatabasesUnlessAskedForVolumes()
    {
        await Apply();
        var target = Target();
        var config = RenderFixtures.Config();

        (await target.DestroyEnvironmentAsync(config, new DeleteOptions(), Ct)).ShouldBeEmpty();
        (await target.DescribeKeptAsync(config, new DeleteOptions(), Ct)).First().ShouldContain("--volumes");

        var removed = await target.DestroyEnvironmentAsync(config, new DeleteOptions { RemoveVolumes = true }, Ct);

        removed.ShouldBe(["Render Postgres 'shop-prod-pg' and all its data", "Render Key Value 'shop-prod-cache' and its data"]);
        _api.Datastores.ShouldBeEmpty();
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Logs_TailComesOldestFirst()
    {
        await Apply();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 5; i++)
        {
            _api.Logs.Add(new RenderLog($"l{i}", now.AddSeconds(-10 + i), $"line {i}", "srv-x-abc", i == 4 ? "error" : "info"));
        }

        var lines = await Target()
            .ReadLogsAsync(RenderFixtures.Config(), new ServiceLogQuery { Service = "api", Tail = 3 }, Ct)
            .ToListAsync(Ct);

        lines.Select(l => l.Text).ShouldBe(["line 2", "line 3", "line 4"]);
        lines[^1].IsError.ShouldBeTrue();
        lines[0].Instance.ShouldBe("srv-x-abc");
        _api.LogQueries.ShouldAllBe(q => q.ResourceIds.Single() == Service("api").Id);
    }

    [Fact]
    public async Task Logs_ForAnUnknownService_SaysSo()
    {
        await Apply();

        var ex = await Should.ThrowAsync<ServiceLogsException>(async () =>
            await Target().ReadLogsAsync(RenderFixtures.Config(), new ServiceLogQuery { Service = "nope" }, Ct).ToListAsync(Ct));

        ex.Message.ShouldContain("'shop-prod-nope'");
    }

    [Fact]
    public async Task Logs_Follow_ReadsNewLinesOnce()
    {
        await Apply();
        var start = DateTimeOffset.UtcNow.AddSeconds(-1);
        _api.Logs.Add(new RenderLog("old", start, "old", null, null));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var lines = new List<string>();

        try
        {
            await foreach (var line in Target().ReadLogsAsync(RenderFixtures.Config(),
                               new ServiceLogQuery { Service = "api", Tail = 10, Follow = true }, cts.Token))
            {
                lines.Add(line.Text);
                if (lines.Count == 1)
                {
                    _api.Logs.Add(new RenderLog("new", DateTimeOffset.UtcNow.AddSeconds(1), "new", null, null));
                }
                else
                {
                    await cts.CancelAsync();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        lines.ShouldBe(["old", "new"]);
    }

    private sealed class RecordingLogger : ILogger<RenderDeploymentTarget>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
