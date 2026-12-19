using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Render.Tests;

public sealed class RenderGeneratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<GeneratedRender> Generate(
        AspireManifest? manifest = null, EnvironmentConfig? config = null, RenderKnownState? known = null)
    {
        config ??= RenderFixtures.Config();
        return new RenderGenerator().GenerateAsync(
            manifest ?? RenderFixtures.ShopManifest(), config, RenderTargetConfig.From(config), known, _ => null, Ct);
    }

    private static readonly RenderKnownState Known = new()
    {
        Hosts = new Dictionary<string, string> { ["catalog"] = "shop-prod-catalog-x1y2", ["search"] = "shop-prod-search-k9k9" },
        Connections = new Dictionary<string, RenderDbConnection>
        {
            ["pg"] = RenderDbConnection.Parse("postgresql://appdb_user:p%40ss@dpg-abc-a/appdb", RenderDatastoreKind.Postgres),
            ["cache"] = RenderDbConnection.Parse("redis://red-xyz:6379", RenderDatastoreKind.KeyValue)
        }
    };

    [Fact]
    public async Task Shop_MatchesSnapshot()
    {
        var render = await Generate();

        render.Problems.ShouldBeEmpty();
        Snapshot.Verify("shop/shop-prod.render.json",
            render.ToDisplayJson().ToJsonString(GeneratedRender.FileJsonOptions) + "\n");
    }

    [Fact]
    public async Task Resources_BecomeTheRightKindOfService()
    {
        var render = await Generate();

        render.Services.ToDictionary(s => s.Resource, s => s.ApiType).ShouldBe(new Dictionary<string, string>
        {
            ["catalog"] = "private_service",
            ["search"] = "private_service",
            ["api"] = "web_service",
            ["orders"] = "background_worker"
        });
        render.Databases.Select(d => (d.Resource, d.Kind)).ShouldBe(
            [("pg", RenderDatastoreKind.Postgres), ("cache", RenderDatastoreKind.KeyValue)]);
        render.Services.Select(s => s.Name).ShouldAllBe(n => n.StartsWith("shop-prod-"));
    }

    [Fact]
    public async Task AWebService_GetsPort_SoRenderRoutesToIt()
    {
        var api = (await Generate()).Services.Single(s => s.Resource == "api");

        api.Env["PORT"].ShouldBe(api.Env["HTTP_PORTS"]);
        api.HttpPort.ShouldNotBeNull();
    }

    [Fact]
    public async Task Images_AreFullReferences_WithTheConfiguredTag()
    {
        var render = await Generate();

        render.Services.Single(s => s.Resource == "api").ImagePath.ShouldBe("ghcr.io/acme/api:v1.2.0");
        render.Services.Single(s => s.Resource == "catalog").ImagePath.ShouldBe("ghcr.io/acme/catalog:2.1");
        render.Services.Single(s => s.Resource == "search").ImagePath.ShouldBe("docker.io/getmeili/meilisearch:v1.10");
    }

    [Fact]
    public async Task BeforeAnythingExists_ReferencesArePlaceholders_AndPasswordsStaySecret()
    {
        var api = (await Generate()).Services.Single(s => s.Resource == "api");

        api.Env["CATALOG_HTTP"].ShouldBe("http://shop-prod-catalog:9000");
        api.DisplayEnv["ConnectionStrings__appdb"].ShouldBe(
            "Host=<shop-prod-pg.host>;Port=5432;Username=<shop-prod-pg.user>;Password=****;Database=appdb");
        api.SecretKeys.ShouldContain("ConnectionStrings__appdb");
        api.SecretKeys.ShouldContain("API_KEY");
    }

    [Fact]
    public async Task OnceThingsExist_ReferencesUseSlugsAndRealConnections()
    {
        var api = (await Generate(known: Known)).Services.Single(s => s.Resource == "api");

        api.Env["CATALOG_HTTP"].ShouldBe("http://shop-prod-catalog-x1y2:9000");
        api.Env["SEARCH_HTTP"].ShouldBe("http://shop-prod-search-k9k9:7700");
        api.Env["ConnectionStrings__appdb"].ShouldBe("Host=dpg-abc-a;Port=5432;Username=appdb_user;Password=p@ss;Database=appdb");
        api.Env["ConnectionStrings__cache"].ShouldBe("red-xyz:6379");
        // The container's user in Aspire's URI becomes Render's user, and its password Render's password.
        api.Env["APPDB_URI"].ShouldBe("postgresql://appdb_user:p@ss@dpg-abc-a:5432/appdb");
        api.DisplayEnv["APPDB_URI"].ShouldNotContain("p@ss");
    }

    [Fact]
    public async Task TheAppHostsDatabasePasswords_AreNotSentAnywhere()
    {
        var render = await Generate(known: Known);

        render.Services.SelectMany(s => s.Env.Values)
            .ShouldNotContain(v => v.Contains(RenderFixtures.PgPassword) || v.Contains(RenderFixtures.CachePassword));
    }

    [Fact]
    public async Task AVolume_BecomesADisk()
    {
        var search = (await Generate()).Services.Single(s => s.Resource == "search");

        search.Disk.ShouldBe(new DesiredDisk("data", "/meili_data", 1));
        search.Instances.ShouldBe(1);
    }

    [Fact]
    public async Task ADisk_WithSeveralInstances_IsAProblem()
    {
        var config = RenderFixtures.Config(c => c.Services["search"] = new RenderServiceConfig { Instances = 3 });

        (await Generate(config: config)).Problems.ShouldContain(p => p.Contains("search") && p.Contains("one instance"));
    }

    [Fact]
    public async Task TheFreePlan_IsForWebServicesOnly()
    {
        var config = RenderFixtures.Config(c => c.DefaultPlan = "free");

        var problems = (await Generate(config: config)).Problems;

        problems.ShouldContain(p => p.StartsWith("orders:") && p.Contains("free plan"));
        problems.ShouldNotContain(p => p.StartsWith("api:") && p.Contains("free plan"));
    }

    [Fact]
    public async Task ContainerArgs_AreDroppedWithAWarning_ForAContainerKeptAsAService()
    {
        var config = RenderFixtures.Config(c => c.Databases["cache"] = new RenderDatabaseConfig { Mode = RenderDatabaseMode.Container });

        var render = await Generate(config: config);

        render.Services.ShouldContain(s => s.Resource == "cache" && s.Type == RenderServiceType.Private);
        render.Warnings.ShouldContain(w => w.StartsWith("cache:") && w.Contains("args"));
    }

    [Fact]
    public async Task Postgres_TakesTheImagesMajorVersion_AndTheChildsDatabaseName()
    {
        var pg = (await Generate()).Databases.Single(d => d.IsPostgres);

        pg.Version.ShouldBe("17");
        pg.DatabaseName.ShouldBe("appdb");
        pg.Plan.ShouldBe("basic_256mb");

        var body = pg.CreateBody("tea-1", "evm-1", "frankfurt", []);
        body["databaseName"]!.GetValue<string>().ShouldBe("appdb");
        body["ipAllowList"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnknownRegion_IsAProblem()
    {
        (await Generate(config: RenderFixtures.Config(c => c.Region = "ams"))).Problems
            .ShouldContain(p => p.Contains("'ams' isn't a Render region"));
    }

    [Fact]
    public async Task CustomDomains_OnlyOnWebServices()
    {
        var config = RenderFixtures.Config(c => c.Services["catalog"] = new RenderServiceConfig { CustomDomains = ["catalog.example.com"] });

        (await Generate(config: config)).Problems.ShouldContain(p => p.StartsWith("catalog:") && p.Contains("custom domains"));
    }

    [Fact]
    public async Task TheWrittenFile_HoldsNoSecret()
    {
        using var dir = new RenderFixtures.TempDir();
        var render = await Generate(known: Known);

        var path = await RenderGenerator.WriteAsync(render, dir.Path, Ct);

        Path.GetFileName(path).ShouldBe("shop-prod.render.json");
        var text = await File.ReadAllTextAsync(path, Ct);
        text.ShouldNotContain(RenderFixtures.ApiKey);
        text.ShouldNotContain("p@ss");
        JsonNode.Parse(text)!["services"]!.AsArray().Count.ShouldBe(4);
    }

    [Fact]
    public void CreateBody_SendsWhatRendersApiExpects()
    {
        var service = new DesiredService
        {
            Resource = "api", Name = "shop-prod-api", Type = RenderServiceType.Web, ImagePath = "ghcr.io/acme/api:1",
            Plan = "standard", Instances = 2, HealthCheckPath = "/health", Env = new Dictionary<string, string> { ["A"] = "1" },
            SecretKeys = new HashSet<string>(), DisplayEnv = new Dictionary<string, string>()
        };

        var body = service.CreateBody("tea-1", "evm-1", "oregon", "rgc-1");

        JsonNode.DeepEquals(body, JsonNode.Parse(
            """
            {
              "type": "web_service", "name": "shop-prod-api", "ownerId": "tea-1",
              "image": { "ownerId": "tea-1", "imagePath": "ghcr.io/acme/api:1", "registryCredentialId": "rgc-1" },
              "envVars": [ { "key": "A", "value": "1" } ],
              "environmentId": "evm-1",
              "serviceDetails": {
                "runtime": "image", "plan": "standard", "healthCheckPath": "/health", "renderSubdomainPolicy": "enabled",
                "region": "oregon", "numInstances": 2
              }
            }
            """)).ShouldBeTrue(body.ToJsonString());
    }

    [Theory]
    [InlineData("postgresql://u:p@dpg-1-a/db", "dpg-1-a", 5432, "u", "p", "db")]
    [InlineData("postgresql://u:p%2Fq@dpg-1-a:6543/db", "dpg-1-a", 6543, "u", "p/q", "db")]
    [InlineData("redis://red-1:6379", "red-1", 6379, null, null, null)]
    [InlineData("rediss://default:secret@red-1:6380", "red-1", 6380, "default", "secret", null)]
    public void ConnectionStrings_AreRead(string text, string host, int port, string? user, string? password, string? database)
    {
        var kind = text.StartsWith("postgres", StringComparison.Ordinal) ? RenderDatastoreKind.Postgres : RenderDatastoreKind.KeyValue;

        RenderDbConnection.Parse(text, kind).ShouldBe(new RenderDbConnection(host, port, user, password, database));
    }

    [Theory]
    [InlineData("nginx", null, "docker.io/library/nginx:latest")]
    [InlineData("docker.io/library/nginx:1.27", "v9", "docker.io/library/nginx:1.27")]
    [InlineData("acme/api", "v9", "docker.io/acme/api:v9")]
    [InlineData("ghcr.io/acme/api@sha256:abc", "v9", "ghcr.io/acme/api@sha256:abc")]
    [InlineData("localhost:5000/api", "v1", "localhost:5000/api:v1")]
    public void ImagePath_IsAFullReference(string image, string? tag, string expected)
        => RenderNames.ImagePath(image, tag).ShouldBe(expected);
}
