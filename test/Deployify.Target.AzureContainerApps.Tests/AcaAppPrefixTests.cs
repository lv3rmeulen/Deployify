using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// <c>appPrefix</c>: a PR environment runs <c>pr-42-api</c> next to its base's <c>api</c> in the same
/// resource group and Container Apps environment, and never touches the base's apps.
/// </summary>
public sealed class AcaAppPrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── Names ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, "api", "api")]
    [InlineData("", "api", "api")]
    [InlineData("pr-42", "api", "pr-42-api")]
    [InlineData("pr-42", "Order_Service", "pr-42-order-service")]
    [InlineData("42", "api", "a-42-api")]
    public void App_IsThePrefixAndTheService(string? prefix, string service, string expected)
        => AcaNames.App(prefix, service).ShouldBe(expected);

    [Fact]
    public void App_LongNames_AreShortenedToAValidUniqueName()
    {
        var a = AcaNames.App("pr-1234", "notification-dispatcher-service");
        var b = AcaNames.App("pr-1234", "notification-dispatcher-scheduler");

        a.Length.ShouldBeLessThanOrEqualTo(AcaNames.MaxLength);
        b.Length.ShouldBeLessThanOrEqualTo(AcaNames.MaxLength);
        a.ShouldNotBe(b);
        a.ShouldMatch("^[a-z][a-z0-9-]*[a-z0-9]$");
        a.ShouldNotContain("--");
        a.ShouldStartWith("pr-1234-notification-");
    }

    [Theory]
    [InlineData("pr-42", "pr-42-api", null, "api")]                   // from before the service tag
    [InlineData("pr-42", "api", null, null)]                          // the base's app
    [InlineData("pr-42", "pr-7-api", null, null)]                     // another PR environment's
    [InlineData(null, "api", null, "api")]
    [InlineData(null, "pr-42-api", "api", null)]                      // the base never sees a PR app as its api
    [InlineData("pr-1234", "pr-1234-notification-dis-6f0c2a", "notification-dispatcher-service", null)] // tag that doesn't fit
    public void Service_IsOnlyFoundForThisPrefixsApps(string? prefix, string app, string? tag, string? expected)
        => AcaNames.Service(prefix, app, tag).ShouldBe(expected);

    [Fact]
    public void Service_ReadsALongNameBackFromItsTag()
    {
        var app = AcaNames.App("pr-1234", "notification-dispatcher-service");
        AcaNames.Service("pr-1234", app, "notification-dispatcher-service").ShouldBe("notification-dispatcher-service");
    }

    // ── Listing and ownership ─────────────────────────────────────────────────

    private const string List = """
        [
          {"name":"api","id":"/x/api","tags":{"deployify-managed-by":"deployify","deployify-env":"prod"}},
          {"name":"worker","id":"/x/worker","tags":{"deployify-managed-by":"deployify"}},
          {"name":"pr-42-api","id":"/x/pr-42-api","tags":{"deployify-managed-by":"deployify","deployify-env":"pr-42","deployify-service":"api"}},
          {"name":"pr-7-api","id":"/x/pr-7-api","tags":{"deployify-managed-by":"deployify","deployify-env":"pr-7","deployify-service":"api"}}
        ]
        """;

    [Fact]
    public void APrEnvironment_SeesOnlyItsOwnApps_UnderTheirServiceNames()
    {
        var managed = AcaOwnership.ParseManaged(List, "pr-42");

        managed.ShouldHaveSingleItem().ShouldBe(new AcaManagedApp("api", "/x/pr-42-api", "pr-42"));
        AcaOwnership.ParseServices(List, "pr-42").ShouldBe(["api"]);
    }

    [Fact]
    public void TheBase_NeverSeesItsPrEnvironmentsApps()
    {
        AcaOwnership.ParseManaged(List).Select(m => m.Name).ShouldBe(["api", "worker"]);
        AcaOwnership.ParseServices(List).ShouldBe(["api", "worker"]);
    }

    // ── Specs ─────────────────────────────────────────────────────────────────

    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0", Path = "Api/Api.csproj",
                Bindings = new Dictionary<string, AspireBinding> { ["http"] = new() { ContainerPort = 8080, Protocol = "http" } }
            },
            ["web"] = new()
            {
                Type = "project.v0", Path = "Web/Web.csproj",
                Env = new Dictionary<string, string>
                {
                    ["API_URL"] = "{api.bindings.http.url}",
                    ["REDIS_HOST"] = "{redis.bindings.tcp.host}"
                },
                References = [new AspireReference { Name = "api" }, new AspireReference { Name = "redis" }]
            },
            ["redis"] = new()
            {
                Type = "container.v0", Image = "docker.io/library/redis:7",
                Bindings = new Dictionary<string, AspireBinding> { ["tcp"] = new() { ContainerPort = 6379, Protocol = "tcp" } }
            }
        }
    };

    private static EnvironmentConfig PrConfig()
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = "pr-42";
        var aca = JsonSerializer.Deserialize<Dictionary<string, object?>>(((JsonElement)config.TargetConfig["aca"]!).GetRawText())!;
        aca["appPrefix"] = "pr-42";
        config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(aca);
        return config;
    }

    [Fact]
    public async Task Spec_NamesTheAppWithThePrefix_AndReferencesFollowIt()
    {
        using var dir = new AcaFixtures.TempDir();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance);

        await target.GenerateAsync(Manifest(), PrConfig(), dir.Path, Ct);

        using var api = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir.Path, "api.containerapp.json"), Ct));
        api.RootElement.GetProperty("name").GetString().ShouldBe("pr-42-api");
        // The container keeps the service's name (logs look for it).
        api.RootElement.GetProperty("properties").GetProperty("template").GetProperty("containers")[0]
            .GetProperty("name").GetString().ShouldBe("api");

        var web = await File.ReadAllTextAsync(Path.Combine(dir.Path, "web.containerapp.json"), Ct);
        web.ShouldContain("http://pr-42-api");
        web.ShouldNotContain("\"http://api\"");
        web.ShouldContain("pr-42-redis");
    }

    [Fact]
    public async Task Spec_PrefixesDaprAppIds_SinceTheyAreUniquePerContainerAppsEnvironment()
    {
        var manifest = AcaFixtures.SingleService("orders");
        manifest.Resources["orders"].Annotations = new Dictionary<string, string>
        {
            ["dapr/enabled"] = "true", ["dapr/app-id"] = "orders"
        };

        var app = (await new AcaManifestGenerator().GenerateAsync(manifest, PrConfig(), new AcaTargetConfig { AppPrefix = "pr-42" }, Ct))
            .ShouldHaveSingleItem();

        app.Name.ShouldBe("orders"); // service names stay the keys
        app.DaprAppId.ShouldBe("pr-42-orders");
    }

    // ── az calls ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_CreatesItsOwnApp_NextToTheBasesAppOfTheSameService()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, List, ""))
            .When(["containerapp", "create"], new ProcessResult(0, """{"id":"/x/pr-9-api"}""", ""));
        var client = new AcaCliClient(new AcaTargetConfig { AppPrefix = "pr-9", DeployifyEnvironment = "pr-9" }, NullLogger.Instance, fake);

        await client.DeployAppAsync("api.containerapp.json", "api", Ct);

        // The base's "api" is there, but it isn't this environment's: create, never update it.
        fake.Calls.ShouldNotContain(c => c.Args.Contains("update"));
        var create = fake.Single("containerapp", "create").Args.ToList();
        create[create.IndexOf("--name") + 1].ShouldBe("pr-9-api");
        var tag = fake.Single("resource", "tag").Args;
        tag.ShouldContain("deployify-service=api");
        tag.ShouldContain("deployify-env=pr-9");
    }

    [Fact]
    public async Task EveryAppCall_NamesThePrefixedApp()
    {
        var fake = new FakeProcessRunner { Default = new ProcessResult(0, "{}", "") };
        var client = new AcaCliClient(new AcaTargetConfig { AppPrefix = "pr-42" }, NullLogger.Instance, fake);

        await client.GetAppAsync("api", Ct);
        await client.GetRevisionAsync("api", "r1", Ct);
        await client.SetTrafficAsync("api", new Dictionary<string, int> { ["r1"] = 100 }, Ct);
        await client.DeactivateRevisionAsync("api", "r1", Ct);
        await client.DeleteAppAsync("api", Ct);

        fake.Calls.Count.ShouldBe(5);
        fake.Calls.ShouldAllBe(c => c.Args[c.Args.ToList().IndexOf("--name") + 1] == "pr-42-api");
    }

    [Fact]
    public async Task Destroy_OfAPrEnvironment_DeletesItsOwnAppOnly()
    {
        var fake = new FakeProcessRunner().When(["containerapp", "list"], new ProcessResult(0, List, ""));
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };
        var config = PrConfig();

        var managed = await target.ListManagedAsync(config, Ct);
        managed.Select(m => m.Name).ShouldBe(["api"]);
        await target.DeleteServiceAsync(config, "api", new DeleteOptions(), Ct);

        var delete = fake.Single("containerapp", "delete").Args.ToList();
        delete[delete.IndexOf("--name") + 1].ShouldBe("pr-42-api");
    }
}
