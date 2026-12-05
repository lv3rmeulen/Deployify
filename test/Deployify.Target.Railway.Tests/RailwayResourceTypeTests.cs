using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>MySQL, MongoDB, volumes, TCP proxies, custom domains and buckets.</summary>
public sealed class RailwayResourceTypeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<GeneratedRailwayApp> Generate(AspireManifest manifest, Action<RailwayTargetConfig>? configure = null)
    {
        var config = RailwayFixtures.Config(configure);
        return new RailwayGenerator().GenerateAsync(manifest, config, RailwayTargetConfig.From(config), _ => null, Ct);
    }

    private static string Variable(GeneratedRailwayApp app, string service, string key)
        => app.Find($"service.{service}")!.Variables[key]!["value"]!.GetValue<string>();

    [Fact]
    public async Task MySqlAndMongo_BecomeRailwayDatabases()
    {
        var app = await Generate(RailwayFixtures.DataManifest());

        app.Problems.ShouldBeEmpty();
        app.Find("database.mysql")!.Node["engine"]!.GetValue<string>().ShouldBe("mysql");
        app.Find("database.mysql")!.Node["output"]!.GetValue<string>().ShouldBe("MYSQL_URL");
        app.Find("database.mysql")!.Image.ShouldBe("docker.io/library/mysql:9.4");
        app.Find("database.mongo")!.Node["engine"]!.GetValue<string>().ShouldBe("mongo");
        Variable(app, "web", "ConnectionStrings__shopdb")
            .ShouldBe("Server=${{mysql.RAILWAY_PRIVATE_DOMAIN}};Port=3306;User ID=${{mysql.MYSQLUSER}};Password=${{mysql.MYSQLPASSWORD}};Database=${{mysql.MYSQLDATABASE}}");
        Variable(app, "web", "ConnectionStrings__events")
            .ShouldBe("mongodb://${{mongo.MONGOUSER}}:${{mongo.MONGOPASSWORD}}@${{mongo.RAILWAY_PRIVATE_DOMAIN}}:27017/events?authSource=admin");
        app.Warnings.ShouldContain("mysql: the app's database 'shopdb' is Railway's MySQL database, which is named 'railway'.");
    }

    [Fact]
    public async Task AContainersFirstVolume_IsMounted_AndTheRestAreDropped()
    {
        var app = await Generate(RailwayFixtures.DataManifest());

        var mqtt = app.Find("service.mqtt")!;
        mqtt.VolumeName.ShouldBe("mqtt-data");
        mqtt.Node["volumeAttachments"]!.ToJsonString().ShouldBe("""{"mqtt-data":{"volume":"volume.mqtt-data","mountPath":"/mosquitto/data"}}""");
        app.Find("volume.mqtt-data").ShouldNotBeNull();
        app.Deployables.ShouldNotContain(r => r.Type == "volume");
        app.Warnings.ShouldContain("mqtt: Railway mounts one volume per service; only the first of its 2 volumes is kept.");
        app.Warnings.ShouldContain("mqtt: Railway can't mount files from your machine, so its bind mounts are dropped.");
    }

    [Fact]
    public async Task VolumeMountPath_OverridesTheAppHost()
    {
        var app = await Generate(RailwayFixtures.DataManifest(),
            c => c.Services["mqtt"] = new RailwayServiceConfig { VolumeMountPath = "/data" });

        app.Find("service.mqtt")!.Node["volumeAttachments"]!["mqtt-data"]!["mountPath"]!.GetValue<string>().ShouldBe("/data");
    }

    [Fact]
    public async Task AnExternalTcpEndpoint_GetsAPublicTcpProxy_UnlessTurnedOff()
    {
        var app = await Generate(RailwayFixtures.DataManifest());
        var off = await Generate(RailwayFixtures.DataManifest(), c => c.Services["mqtt"] = new RailwayServiceConfig { TcpProxy = false });

        app.Find("service.mqtt")!.Node["networking"]!.ToJsonString().ShouldBe("""{"tcpProxies":{"1883":{}}}""");
        off.Find("service.mqtt")!.Node["networking"].ShouldBeNull();
        off.Warnings.ShouldContain(w => w.StartsWith("mqtt: Services.mqtt.TcpProxy is false"));
    }

    [Fact]
    public async Task CustomDomains_NeedAnExternalHttpEndpoint()
    {
        var app = await Generate(RailwayFixtures.ShopManifest(), c =>
        {
            c.Services["api"] = new RailwayServiceConfig { CustomDomains = ["Shop.Example.com"] };
            c.Services["catalog"] = new RailwayServiceConfig { CustomDomains = ["catalog.example.com"] };
        });

        app.Find("service.api")!.CustomDomains.ShouldBe(["shop.example.com"]);
        app.Problems.ShouldContain(p => p.StartsWith("catalog: Services.catalog.CustomDomains needs an external HTTP endpoint"));
    }

    [Fact]
    public async Task Buckets_AreResources_ThatTheirServicesDependOn()
    {
        var app = await Generate(RailwayFixtures.ShopManifest(), c =>
            c.Buckets["media"] = new RailwayBucketConfig { Region = "ams", Services = ["api"] });

        var bucket = app.Find("bucket.media")!;
        bucket.Node.ToJsonString().ShouldBe("""{"address":"bucket.media","type":"bucket","name":"media","config":{"region":"ams"}}""");
        app.Find("service.api")!.Dependencies.ShouldContain("media");
        app.Find("service.api")!.DisplayEnv["AWS_SECRET_ACCESS_KEY"].ShouldBe("(from bucket media)");
    }

    [Fact]
    public async Task Buckets_AreChecked()
    {
        var app = await Generate(RailwayFixtures.ShopManifest(), c =>
        {
            c.Buckets["media"] = new RailwayBucketConfig { Region = "fra", Services = ["api"] };
            c.Buckets["backups"] = new RailwayBucketConfig { Services = ["nope"] };
            c.Buckets["exports"] = new RailwayBucketConfig { Services = ["orders"] };
            c.Buckets["imports"] = new RailwayBucketConfig { Services = ["orders"] };
        });

        app.Problems.ShouldContain("bucket media: Region must be sjc, iad, ams or sin, not 'fra'.");
        app.Problems.ShouldContain("bucket backups: 'nope' isn't a service Deployify deploys to Railway.");
        app.Problems.ShouldContain(p => p.StartsWith("orders: buckets exports and imports both use the variable prefix 'AWS_'"));
    }

    // ── Change sets ──────────────────────────────────────────────────────────

    private readonly FakeRailwayApi _railway = new();

    private async Task<LocalChangeSet> Build(AspireManifest manifest, Action<RailwayTargetConfig>? configure = null)
    {
        var config = RailwayFixtures.Config(configure);
        var cfg = RailwayTargetConfig.From(config);
        var app = await new RailwayGenerator().GenerateAsync(manifest, config, cfg, _ => null, Ct);
        var live = new LiveEnvironment(
            await _railway.GetEnvironmentAsync(FakeRailwayApi.EnvironmentId, Ct),
            await _railway.ListServicesAsync(RailwayFixtures.ProjectId, Ct),
            await _railway.ListVolumesAsync(RailwayFixtures.ProjectId, Ct),
            await _railway.ListBucketsAsync(RailwayFixtures.ProjectId, Ct));
        return ChangeSetBuilder.Build(app, live, cfg);
    }

    [Fact]
    public async Task VolumesAndBuckets_AreCreatedFirst()
    {
        var local = await Build(RailwayFixtures.DataManifest(), c => c.Buckets["media"] = new RailwayBucketConfig { Services = ["web"] });

        local.Changes.Take(2).Select(c => c!["address"]!.GetValue<string>()).ShouldBe(["volume.mqtt-data", "bucket.media"]);
    }

    [Fact]
    public async Task AVolumeForAnExistingService_IsCreatedAndMounted()
    {
        _railway.AddService("mqtt", new JsonObject
        {
            ["source"] = new JsonObject { ["image"] = "docker.io/library/eclipse-mosquitto:2.0" },
            ["deploy"] = new JsonObject { ["numReplicas"] = 1 },
            ["networking"] = new JsonObject { ["tcpProxies"] = new JsonObject { ["1883"] = new JsonObject() } }
        }, owner: "deployify");

        var local = await Build(RailwayFixtures.DataManifest());

        local.Changes.Where(c => c!["address"]!.GetValue<string>() is "volume.mqtt-data" or "service.mqtt")
            .Select(c => $"{c!["kind"]} {c["address"]} {c["field"]}").ShouldBe([
                "resource.create volume.mqtt-data ",
                "resource.update service.mqtt volumeAttachments"
            ]);
    }

    [Fact]
    public async Task AMissingTcpProxy_IsAdded_AndOthersAreLeftAlone()
    {
        _railway.AddService("mqtt", new JsonObject
        {
            ["source"] = new JsonObject { ["image"] = "docker.io/library/eclipse-mosquitto:2.0" },
            ["deploy"] = new JsonObject { ["numReplicas"] = 1 },
            ["networking"] = new JsonObject { ["tcpProxies"] = new JsonObject { ["9001"] = new JsonObject() } }
        }, owner: "deployify");

        var local = await Build(RailwayFixtures.DataManifest());

        var change = local.Changes.Single(c => c!["address"]!.GetValue<string>() == "service.mqtt" && c["field"]?.GetValue<string>() == "networking");
        change!["after"]!.ToJsonString().ShouldBe("""{"tcpProxies":{"1883":{}}}""");
    }

    [Fact]
    public async Task AnExistingVolumeDeployifyDidntCreate_IsAdoptedWithItsService()
    {
        _railway.AddService("mqtt", new JsonObject(), owner: "deployify");
        _railway.AddVolume("mqtt-data");

        var blocked = await Build(RailwayFixtures.DataManifest());
        var adopted = await Build(RailwayFixtures.DataManifest(), c => c.Adopt.Add("mqtt"));

        blocked.Blocked["mqtt-data"].ShouldContain("Add \"mqtt\" to TargetConfig.railway.Adopt");
        adopted.Blocked.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABucketsRegion_StaysWhereItIs()
    {
        _railway.AddBucket("media", region: "iad", owner: "deployify");

        var local = await Build(RailwayFixtures.ShopManifest(), c => c.Buckets["media"] = new RailwayBucketConfig { Region = "ams", Services = ["api"] });

        local.Notes.ShouldContain("bucket media is in iad; a bucket's region can't change, so it stays there (the config asks for ams).");
    }
}
