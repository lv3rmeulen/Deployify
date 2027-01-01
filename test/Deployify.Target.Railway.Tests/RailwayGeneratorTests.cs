using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

public sealed class RailwayGeneratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<GeneratedRailwayApp> Generate(
        AspireManifest? manifest = null, EnvironmentConfig? config = null, Func<string, string?>? variables = null)
    {
        config ??= RailwayFixtures.Config();
        return new RailwayGenerator().GenerateAsync(
            manifest ?? RailwayFixtures.ShopManifest(), config, RailwayTargetConfig.From(config), variables ?? (_ => null), Ct);
    }

    private static string Variable(GeneratedRailwayApp app, string service, string key)
        => app.Find($"service.{service}")!.Variables[key]!["value"]!.GetValue<string>();

    [Fact]
    public async Task Shop_MatchesSnapshot()
    {
        using var dir = new RailwayFixtures.TempDir();
        var app = await Generate();
        var config = RailwayFixtures.Config();

        var path = await RailwayGenerator.WriteAsync(app, RailwayTargetConfig.From(config), dir.Path, Ct);

        app.Problems.ShouldBeEmpty();
        Path.GetFileName(path).ShouldBe("railway.prod.json");
        Snapshot.Verify("shop/railway.prod.json", await File.ReadAllTextAsync(path, Ct));
    }

    [Fact]
    public async Task WrittenFile_HoldsNoSecret()
    {
        using var dir = new RailwayFixtures.TempDir();
        var app = await Generate();

        var text = await File.ReadAllTextAsync(
            await RailwayGenerator.WriteAsync(app, RailwayTargetConfig.From(RailwayFixtures.Config()), dir.Path, Ct), Ct);

        text.ShouldNotContain(RailwayFixtures.ApiKey);
        text.ShouldNotContain(RailwayFixtures.PgPassword);
        app.Find("service.api")!.SecretVariables.ShouldBe(["API_KEY"]);
        Variable(app, "api", "API_KEY").ShouldBe(RailwayFixtures.ApiKey);
    }

    /// <summary>Aspire asks for the password in a URI to be encoded, but this is Railway's to fill in.</summary>
    [Fact]
    public async Task AnEncodedPassword_StaysAReferenceThatRailwayKnows()
    {
        var manifest = RailwayFixtures.ShopManifest();
        manifest.Resources["pg-password-uri-encoded"] = System.Text.Json.JsonSerializer.Deserialize<AspireResource>(
            """{ "type": "annotated.string", "value": "{pg-password.value}", "filter": "uri" }""")!;
        manifest.Resources["api"].Env!["APPDB_URI"] = "postgresql://app:{pg-password-uri-encoded.value}@{pg.bindings.tcp.host}/appdb";

        Variable(await Generate(manifest), "api", "APPDB_URI").ShouldBe("postgresql://app:${{pg.PGPASSWORD}}@${{pg.PGHOST}}/appdb");
    }

    [Fact]
    public async Task DatabaseReferences_BecomeRailwayReferenceVariables()
    {
        var app = await Generate();

        Variable(app, "api", "ConnectionStrings__appdb")
            .ShouldBe("Host=${{pg.PGHOST}};Port=5432;Username=${{pg.PGUSER}};Password=${{pg.PGPASSWORD}};Database=${{pg.PGDATABASE}}");
        Variable(app, "api", "ConnectionStrings__cache").ShouldBe("${{cache.RAILWAY_PRIVATE_DOMAIN}}:6379,password=${{cache.REDISPASSWORD}}");
        Variable(app, "api", "CATALOG_HTTP").ShouldBe("http://${{catalog.RAILWAY_PRIVATE_DOMAIN}}:9000");
        app.Resources.SelectMany(r => r.Variables.Select(v => v.Value!["value"]!.GetValue<string>()))
            .ShouldNotContain(v => v.Contains(RailwayFixtures.PgPassword) || v.Contains(RailwayFixtures.CachePassword));
    }

    [Fact]
    public async Task PostgresAndRedis_BecomeRailwayDatabases()
    {
        var app = await Generate();

        var pg = app.Find("database.pg")!;
        pg.Node["engine"]!.GetValue<string>().ShouldBe("postgres");
        pg.Image.ShouldBe("ghcr.io/railwayapp-templates/postgres-ssl:17");
        app.Find("database.cache")!.Image.ShouldBe(RailwayDatabases.RedisImage);
        app.Find("service.pg").ShouldBeNull();
        app.Warnings.ShouldContain(w => w.Contains("'appdb' is Railway's Postgres database"));
    }

    [Fact]
    public async Task OnlyExternalHttp_GetsAPublicDomain()
    {
        var app = await Generate();

        app.Find("service.api")!.PublicPort.ShouldBe(8080);
        app.Find("service.catalog")!.PublicPort.ShouldBeNull();
        app.Find("service.orders")!.Description.ShouldBe("worker");
    }

    [Fact]
    public async Task BuiltImages_ArePinnedToTheRegistry()
    {
        var app = await Generate();

        app.Find("service.api")!.Image.ShouldBe("ghcr.io/acme/api:v1.2.0");
        app.Find("service.catalog")!.Image.ShouldBe("ghcr.io/acme/catalog:2.1");
    }

    [Fact]
    public async Task BuiltImages_WithoutARegistry_AreAProblem()
    {
        var config = RailwayFixtures.Config();
        config.ContainerRegistry = null;

        var app = await Generate(config: config);

        app.Problems.ShouldContain(p => p.StartsWith("api: Railway pulls the images Deployify builds"));
    }

    [Fact]
    public async Task Region_PutsTheReplicasThere()
    {
        var app = await Generate(config: RailwayFixtures.Config(c =>
        {
            c.Region = "europe-west4-drams3a";
            c.Services["api"] = new RailwayServiceConfig { Replicas = 3, HealthCheckPath = "health" };
        }));

        var deploy = (JsonObject)app.Find("service.api")!.Node["deploy"]!;
        deploy["multiRegionConfig"]!["europe-west4-drams3a"]!["numReplicas"]!.GetValue<int>().ShouldBe(3);
        deploy["healthcheckPath"]!.GetValue<string>().ShouldBe("/health");
        deploy.ContainsKey("numReplicas").ShouldBeFalse();
    }

    [Fact]
    public async Task RegistryCredentials_GoOnBuiltImagesOnly_AndAreMaskedInTheFile()
    {
        var app = await Generate(
            config: RailwayFixtures.Config(c => c.RegistryCredentialsVariable = "GHCR_CREDENTIALS"),
            variables: name => name == "GHCR_CREDENTIALS" ? "acme:ghp_secret" : null);

        app.Find("service.api")!.Node["deploy"]!["registryCredentials"]!["password"]!.GetValue<string>().ShouldBe("ghp_secret");
        app.Find("service.api")!.DisplayNode().ToJsonString().ShouldNotContain("ghp_secret");
        app.Find("service.catalog")!.Node["deploy"]!["registryCredentials"].ShouldBeNull();
    }

    [Fact]
    public async Task ContainerMode_KeepsTheDatabaseAsAService()
    {
        var app = await Generate(config: RailwayFixtures.Config(c =>
            c.Databases["cache"] = new RailwayDatabaseConfig { Mode = RailwayDatabaseMode.Container }));

        app.Find("database.cache").ShouldBeNull();
        app.Find("service.cache")!.Image.ShouldBe("docker.io/library/redis:8.2");
        app.Warnings.ShouldContain(w => w.StartsWith("cache: its container args aren't passed on"));
    }

    [Fact]
    public async Task TwoDatabasesOnOnePostgres_IsAProblem()
    {
        var manifest = RailwayFixtures.ShopManifest();
        manifest.Resources["reports"] = new AspireResource { Type = "value.v0", ConnectionString = "{pg.connectionString};Database=reports" };

        var app = await Generate(manifest);

        app.Problems.ShouldContain(p => p.StartsWith("pg: Railway's Postgres holds one database"));
    }
}
