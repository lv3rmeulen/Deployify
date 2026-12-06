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

namespace Deployify.Target.Fly.Tests;

public sealed class FlyGeneratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<GeneratedFly> Generate(AspireManifest? manifest = null, EnvironmentConfig? config = null, FlyKnownState? known = null)
    {
        config ??= FlyFixtures.Config();
        return new FlyGenerator().GenerateAsync(manifest ?? FlyFixtures.ShopManifest(), config, FlyTargetConfig.From(config), known, Ct);
    }

    private static readonly FlyKnownState Known = new()
    {
        Connections = new Dictionary<string, FlyDbConnection>
        {
            ["pg"] = new("direct.pg0001.flympg.net", 5432, "fly-user", "p@ss")
        }
    };

    [Fact]
    public async Task Shop_MatchesSnapshot()
    {
        var fly = await Generate();

        fly.Problems.ShouldBeEmpty();
        Snapshot.Verify("shop/shop-prod.fly.json", fly.ToDisplayJson().ToJsonString(GeneratedFly.FileJsonOptions) + "\n");
        Snapshot.Verify("shop/shop-prod-api.fly.toml", FlyToml.Write(fly.Apps.Single(a => a.Resource == "api"), fly));
        Snapshot.Verify("shop/shop-prod-search.fly.toml", FlyToml.Write(fly.Apps.Single(a => a.Resource == "search"), fly));
    }

    [Fact]
    public async Task Resources_BecomeAppsWithTheRightExposure_AndPostgresBecomesManaged()
    {
        var fly = await Generate();

        fly.Apps.ToDictionary(a => a.Resource, a => a.Exposure).ShouldBe(new Dictionary<string, FlyExposure>
        {
            ["cache"] = FlyExposure.Private,
            ["catalog"] = FlyExposure.Private,
            ["search"] = FlyExposure.Private,
            ["api"] = FlyExposure.Public,
            ["orders"] = FlyExposure.None
        });
        fly.Databases.Single().Resource.ShouldBe("pg");
        fly.Databases.Single().DatabaseNames.ShouldBe(["appdb"]);
        fly.Apps.Select(a => a.Name).ShouldAllBe(n => n.StartsWith("shop-prod-"));
    }

    [Fact]
    public async Task Apps_ReachEachOtherThroughFlycast()
    {
        var api = (await Generate()).Apps.Single(a => a.Resource == "api");

        api.Env["CATALOG_HTTP"].ShouldBe("http://shop-prod-catalog.flycast:9000");
        api.Env["SEARCH_HTTP"].ShouldBe("http://shop-prod-search.flycast:7700");
        api.Secrets["ConnectionStrings__cache"].ShouldBe($"shop-prod-cache.flycast:6379,password={FlyFixtures.CachePassword}");
    }

    [Fact]
    public async Task Secrets_GoToAppSecrets_NotTheMachineConfig()
    {
        var api = (await Generate(known: Known)).Apps.Single(a => a.Resource == "api");

        api.Secrets.Keys.ShouldBe(["API_KEY", "APPDB_URI", "ConnectionStrings__appdb", "ConnectionStrings__cache"], ignoreOrder: true);
        var config = api.MachineConfig().ToJsonString();
        config.ShouldNotContain(FlyFixtures.ApiKey);
        config.ShouldNotContain("p@ss");
        api.DisplayEnv["API_KEY"].ShouldNotContain(FlyFixtures.ApiKey);
    }

    [Fact]
    public async Task Postgres_ResolvesToTheCluster_OnceItExists()
    {
        var before = (await Generate()).Apps.Single(a => a.Resource == "api");
        var after = (await Generate(known: Known)).Apps.Single(a => a.Resource == "api");

        before.Secrets["ConnectionStrings__appdb"].ShouldContain("<shop-prod-pg.host>");
        after.Secrets["ConnectionStrings__appdb"].ShouldBe(
            "Host=direct.pg0001.flympg.net;Port=5432;Username=fly-user;Password=p@ss;Database=appdb");
        after.Secrets["APPDB_URI"].ShouldBe("postgresql://fly-user:p@ss@direct.pg0001.flympg.net:5432/appdb");
    }

    [Fact]
    public async Task BuiltImages_AreCopiedIntoFlysRegistry_ByDigestWhenPublishRecordedOne()
    {
        var config = FlyFixtures.Config();
        config.PublishedImages.Record("ghcr.io/acme/api", "v1.2.0", "sha256:abababababababababababababababababababababababababababababababab", DateTimeOffset.UnixEpoch);

        var fly = await Generate(config: config);

        var api = fly.Apps.Single(a => a.Resource == "api");
        api.Image.ShouldBe("registry.fly.io/shop-prod-api@sha256:abababababababababababababababababababababababababababababababab");
        api.Copy.ShouldBe(new ImageCopy("ghcr.io/acme/api", "v1.2.0", "sha256:abababababababababababababababababababababababababababababababab", "registry.fly.io/shop-prod-api"));
        var orders = fly.Apps.Single(a => a.Resource == "orders");
        orders.Image.ShouldBe("registry.fly.io/shop-prod-orders:v1.2.0");
        fly.Apps.Single(a => a.Resource == "catalog").Image.ShouldBe("ghcr.io/acme/catalog:2.1");
        fly.Apps.Single(a => a.Resource == "catalog").Copy.ShouldBeNull();
        fly.Apps.Single(a => a.Resource == "search").Image.ShouldBe("docker.io/getmeili/meilisearch:v1.10");
    }

    [Fact]
    public async Task DirectImages_ArePulledFromTheContainerRegistry()
    {
        var api = (await Generate(config: FlyFixtures.Config(c => c.Images = FlyImageSource.Direct))).Apps.Single(a => a.Resource == "api");

        api.Image.ShouldBe("ghcr.io/acme/api:v1.2.0");
        api.Copy.ShouldBeNull();
    }

    [Fact]
    public async Task APublicApp_ServesHttpsOn443_AndItsPortOnFlycast()
    {
        var api = (await Generate()).Apps.Single(a => a.Resource == "api");

        var service = api.MachineConfig()["services"]!.AsArray().Single()!;
        service["internal_port"]!.GetValue<int>().ShouldBe(api.HttpPort!.Value);
        service["ports"]!.AsArray().Select(p => p!["port"]!.GetValue<int>()).ShouldBe([80, 443, api.HttpPort.Value]);
        service["ports"]![0]!["force_https"]!.GetValue<bool>().ShouldBeTrue();
        service["autostop"]!.GetValue<string>().ShouldBe("off");
    }

    [Fact]
    public async Task ContainerEntrypointAndArgs_BecomeTheMachinesInit()
    {
        var cache = (await Generate()).Apps.Single(a => a.Resource == "cache");

        cache.Entrypoint.ShouldBe(["/bin/sh"]);
        cache.Cmd.ShouldBe(["-c", "redis-server --requirepass $REDIS_PASSWORD"]);
    }

    [Fact]
    public async Task AVolume_IsMountedFromOneVolumePerMachine()
    {
        var search = (await Generate()).Apps.Single(a => a.Resource == "search");

        search.Volume.ShouldBe(new DesiredVolume("search_data", "/meili_data", 1));
        var mount = search.MachineConfig("vol_1")["mounts"]!.AsArray().Single()!;
        mount["volume"]!.GetValue<string>().ShouldBe("vol_1");
        mount["path"]!.GetValue<string>().ShouldBe("/meili_data");
    }

    [Fact]
    public async Task Instances_AreSpreadOverTheRegionsInTurn()
    {
        var config = FlyFixtures.Config(c => c.Services["api"] = new FlyServiceConfig { Instances = 3, Regions = ["ams", "iad"] });

        var api = (await Generate(config: config)).Apps.Single(a => a.Resource == "api");

        api.MachinesPerRegion.ShouldBe(new Dictionary<string, int> { ["ams"] = 2, ["iad"] = 1 });
    }

    [Fact]
    public async Task TheConfigHash_ChangesWithTheConfig_AndNotWithSecrets()
    {
        var a = (await Generate()).Apps.Single(x => x.Resource == "api");
        var b = (await Generate(known: Known)).Apps.Single(x => x.Resource == "api");
        var c = (await Generate(config: FlyFixtures.Config(c => c.DefaultMemoryMb = 1024))).Apps.Single(x => x.Resource == "api");

        b.ConfigHash.ShouldBe(a.ConfigHash);
        c.ConfigHash.ShouldNotBe(a.ConfigHash);
    }

    [Fact]
    public async Task WithoutAProject_ItAsksForOne()
    {
        var fly = await Generate(config: FlyFixtures.Config(c => c.Project = null));

        fly.Problems.ShouldContain(p => p.Contains("Set TargetConfig.fly.Project"));
    }

    [Fact]
    public async Task FlysRegistry_CantBeTheContainerRegistry()
    {
        var fly = await Generate(config: FlyFixtures.Config(environment: e => e.ContainerRegistry = "registry.fly.io"));

        fly.Problems.ShouldContain(p => p.Contains("ContainerRegistry can't be registry.fly.io"));
    }

    [Fact]
    public async Task BlueGreen_RefusesAnAppWithAVolume()
    {
        var fly = await Generate(config: FlyFixtures.Config(c => c.Strategy = FlyUpdateStrategy.BlueGreen));

        fly.Problems.ShouldContain(p => p.StartsWith("search: has a volume") && p.Contains("BlueGreen"));
    }

    [Theory]
    [InlineData("shared", 1, 4096, "doesn't fit")]
    [InlineData("performance", 1, 1024, "doesn't fit")]
    [InlineData("shared", 3, 768, "isn't a Machine size")]
    [InlineData("gpu", 1, 256, "use shared or performance")]
    public async Task MachineSizes_AreChecked(string kind, int cpus, int memory, string problem)
    {
        var config = FlyFixtures.Config(c => c.Services["api"] = new FlyServiceConfig { CpuKind = kind, Cpus = cpus, MemoryMb = memory });

        (await Generate(config: config)).Problems.ShouldContain(p => p.StartsWith("api:") && p.Contains(problem));
    }

    [Fact]
    public async Task ASecretArgument_IsRefused()
    {
        var manifest = FlyFixtures.ShopManifest();
        manifest.Resources["cache"].ExtensionData!["args"] = System.Text.Json.JsonSerializer.SerializeToElement(
            new[] { "--requirepass", "{cache-password.value}" });

        (await Generate(manifest)).Problems.ShouldContain(p => p.StartsWith("cache: an argument holds a secret"));
    }

    [Fact]
    public async Task TheReleaseCommand_IsSplitLikeAShellWould()
    {
        var config = FlyFixtures.Config(c => c.Services["api"] = new FlyServiceConfig { ReleaseCommand = "dotnet Shop.Api.dll migrate --to 'v 2'" });

        var api = (await Generate(config: config)).Apps.Single(a => a.Resource == "api");

        api.ReleaseCommand.ShouldBe(["dotnet", "Shop.Api.dll", "migrate", "--to", "v 2"]);
        api.ReleaseConfig()["init"]!["exec"]!.AsArray().Count.ShouldBe(5);
        api.ReleaseConfig()["services"].ShouldBeNull();
    }

    [Fact]
    public async Task Write_PutsAFlyTomlNextToTheFile_ForEachApp()
    {
        var dir = Directory.CreateTempSubdirectory("deployify-fly-gen-").FullName;
        try
        {
            var files = await FlyGenerator.WriteAsync(await Generate(), dir, Ct);

            files[0].ShouldEndWith("shop-prod.fly.json");
            files.Skip(1).Select(Path.GetFileName).ShouldBe(
                ["shop-prod-cache.fly.toml", "shop-prod-catalog.fly.toml", "shop-prod-search.fly.toml", "shop-prod-api.fly.toml", "shop-prod-orders.fly.toml"]);
            (await File.ReadAllTextAsync(files[0], Ct)).ShouldNotContain(FlyFixtures.ApiKey);
            foreach (var toml in files.Skip(1))
            {
                (await File.ReadAllTextAsync(toml, Ct)).ShouldNotContain("S3cret");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
