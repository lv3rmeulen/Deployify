using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>
/// What plan, diff and drift checks see beyond the spec label: traffic pinned to a revision (after a rollback),
/// and settings changed outside Deployify.
/// </summary>
public sealed class CloudRunDriftTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The api service as Cloud Run lists it after a deploy of the generated spec, with <paramref name="edit"/> applied.</summary>
    private static async Task<string> LiveAsync(System.Action<JsonObject>? edit = null, JsonArray? traffic = null)
    {
        var config = Fixtures.Config();
        var cfg = CloudRunDeploymentTarget.GetConfig(config);
        var api = (await new CloudRunManifestGenerator().GenerateAsync(Fixtures.Manifest(), config, cfg, "123456", Ct)).Single(s => s.Name == "api");
        var live = CloudRunManifestGenerator.ForDeploy(CloudRunManifestGenerator.BuildSpec(api, cfg, "deployify-prod"),
            new System.Collections.Generic.Dictionary<string, string> { ["deployify-prod-api-API_KEY"] = "3" }, stableRevision: null);

        // What Cloud Run adds: its defaults, and CPU in millicores.
        var template = live["spec"]!["template"]!;
        template["spec"]!["containerConcurrency"] = 80;
        template["spec"]!["timeoutSeconds"] = 300;
        template["spec"]!["containers"]![0]!["resources"]!["limits"]!["cpu"] = "1000m";
        template["metadata"]!["annotations"]!.AsObject().Remove("autoscaling.knative.dev/minScale");
        template["metadata"]!["name"] = "api-00003-abc";
        live["status"] = new JsonObject
        {
            ["traffic"] = traffic ?? new JsonArray(new JsonObject { ["revisionName"] = "api-00003-abc", ["latestRevision"] = true, ["percent"] = 100 })
        };
        edit?.Invoke(live);
        return $"[{live.ToJsonString()}]";
    }

    private static async Task<DiffEntry> DiffAsync(string live)
    {
        var fake = new FakeProcessRunner().When(["services", "list"], Fixtures.Ok(live));
        return (await Fixtures.Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), "out", Ct)).Single(d => d.ServiceName == "api");
    }

    [Fact]
    public async Task AServiceAsDeployed_IsUnchanged()
        => (await DiffAsync(await LiveAsync())).Kind.ShouldBe(DiffKind.Unchanged);

    [Fact]
    public async Task TrafficPinnedToARevision_AfterARollback_IsAChange()
    {
        var entry = await DiffAsync(await LiveAsync(traffic: new JsonArray(
            new JsonObject { ["revisionName"] = "api-00002-xyz", ["percent"] = 100 })));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("traffic");
        entry.OldValue.ShouldBe("api-00002-xyz 100%");
    }

    [Fact]
    public async Task AnEnvVarChangedInTheConsole_IsAChange()
    {
        var entry = await DiffAsync(await LiveAsync(live =>
            live["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray().Add(new JsonObject { ["name"] = "DEBUG", ["value"] = "1" })));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("env");
        entry.Reason.ShouldBe("changed outside Deployify");
    }

    [Theory]
    [InlineData("image", "europe-docker.pkg.dev/shop/apps/api:hotfix")]
    [InlineData("memory", "2Gi")]
    [InlineData("maxScale", "50")]
    public async Task OtherSettingsChangedOutsideDeployify_AreChanges(string field, string value)
    {
        var entry = await DiffAsync(await LiveAsync(live =>
        {
            var template = live["spec"]!["template"]!;
            var container = template["spec"]!["containers"]![0]!;
            switch (field)
            {
                case "image": container["image"] = value; break;
                case "memory": container["resources"]!["limits"]!["memory"] = value; break;
                default: template["metadata"]!["annotations"]!["autoscaling.knative.dev/maxScale"] = value; break;
            }
        }));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe(field);
    }

    [Fact]
    public async Task IngressChangedOutsideDeployify_IsAChange()
    {
        var entry = await DiffAsync(await LiveAsync(live => live["metadata"]!["annotations"]!["run.googleapis.com/ingress"] = "all"));

        entry.Field.ShouldBe("ingress");
    }
}
