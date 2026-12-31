using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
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
/// Diff, plan and drift on Container Apps: what changed since the last deploy, in the manifest or outside
/// Deployify, from the hashes each deploy records as tags.
/// </summary>
public sealed class AcaDiffTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };

    private static ProcessResult Ok(string stdout) => new(0, stdout, "");

    /// <summary>An app as <c>az containerapp show</c> or <c>list</c> returns it.</summary>
    private static JsonObject AzureApp(string image = "myregistry.azurecr.io/myapp/api:v1.0.0", JsonObject? tags = null) => new()
    {
        ["name"] = "api",
        ["id"] = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/api",
        ["tags"] = tags,
        ["properties"] = new JsonObject
        {
            ["provisioningState"] = "Succeeded",
            ["latestRevisionName"] = "api--v1",
            ["configuration"] = new JsonObject
            {
                ["activeRevisionsMode"] = "Single",
                ["ingress"] = new JsonObject
                {
                    ["external"] = false, ["targetPort"] = 8080, ["transport"] = "Http", ["allowInsecure"] = true,
                    ["fqdn"] = "api.internal.happy-sea.westeurope.azurecontainerapps.io",
                    ["traffic"] = new JsonArray(new JsonObject { ["latestRevision"] = true, ["weight"] = 100 })
                }
            },
            ["template"] = new JsonObject
            {
                ["containers"] = new JsonArray(new JsonObject
                {
                    ["name"] = "api", ["image"] = image,
                    ["resources"] = new JsonObject { ["cpu"] = 0.25, ["memory"] = "0.5Gi", ["ephemeralStorage"] = "1Gi" }
                }),
                ["scale"] = new JsonObject { ["minReplicas"] = 0, ["maxReplicas"] = 3 }
            }
        }
    };

    private static string List(params JsonObject[] apps) => new JsonArray([.. apps]).ToJsonString();

    /// <summary>Applies the single-service manifest against a fake Azure and returns the tags the deploy wrote.</summary>
    private static async Task<(EnvironmentConfig Config, AspireManifest Manifest, string Dir, Dictionary<string, string> Tags)> DeployedAsync(
        AcaFixtures.TempDir dir)
    {
        var manifest = AcaFixtures.SingleService("api");
        var config = AcaFixtures.AcaConfig();
        config.Name = "prod";
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], Ok("[]"))
            .When(["containerapp", "create"], Ok(AzureApp().ToJsonString()))
            .When(["containerapp", "show"], Ok(AzureApp().ToJsonString()));
        var target = Target(fake);
        await target.PlanAsync(manifest, config, dir.Path, Ct);
        (await target.ApplyAsync(manifest, config, dir.Path, Ct)).ShouldAllBe(r => r.Success);

        var args = fake.Single("resource", "tag").Args.ToList();
        var tags = args.Skip(args.IndexOf("--tags") + 1).TakeWhile(a => !a.StartsWith("--"))
            .Select(t => t.Split('=', 2)).ToDictionary(t => t[0], t => t[1]);
        return (config, manifest, dir.Path, tags);
    }

    private static JsonObject Tags(Dictionary<string, string> tags)
        => new(tags.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)));

    private static async Task<DiffEntry> DiffAsync(EnvironmentConfig config, AspireManifest manifest, string dir, string list)
    {
        var fake = new FakeProcessRunner().When(["containerapp", "list"], Ok(list));
        return (await Target(fake).DiffAsync(manifest, config, dir, Ct)).ShouldHaveSingleItem();
    }

    // ── What a deploy records ─────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TagsTheSpecAndWhatAzureRuns()
    {
        using var dir = new AcaFixtures.TempDir();
        var (_, _, path, tags) = await DeployedAsync(dir);

        var spec = await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(path, "api.containerapp.json"), Ct);
        tags[AcaFingerprint.SpecTag].ShouldBe(AcaFingerprint.Spec(spec));
        tags[AcaFingerprint.LiveTag].ShouldBe(AcaFingerprint.Live(System.Text.Json.JsonDocument.Parse(AzureApp().ToJsonString()).RootElement));
        tags["deployify-env"].ShouldBe("prod");
    }

    [Fact]
    public async Task AfterADeploy_NothingHasChanged()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);

        var entry = await DiffAsync(config, manifest, path, List(AzureApp(tags: Tags(tags))));

        entry.Kind.ShouldBe(DiffKind.Unchanged);
    }

    // ── What diff finds ───────────────────────────────────────────────────────

    [Fact]
    public async Task ANewImageTag_IsAChangedSpec()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);
        config.ImageTag = "v2.0.0";

        var entry = await DiffAsync(config, manifest, path, List(AzureApp(tags: Tags(tags))));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("spec");
    }

    [Fact]
    public async Task AnImageChangedInThePortal_IsAChangeOutsideDeployify()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);

        var entry = await DiffAsync(config, manifest, path, List(AzureApp("myregistry.azurecr.io/myapp/api:hotfix", Tags(tags))));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("live");
        entry.Reason!.ShouldContain("outside Deployify");
    }

    [Fact]
    public async Task TrafficAndStatus_AreNotChanges()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);
        var app = AzureApp(tags: Tags(tags));
        app["properties"]!["latestRevisionName"] = "api--v7";
        app["properties"]!["provisioningState"] = "InProgress";
        app["properties"]!["configuration"]!["ingress"]!["traffic"] = new JsonArray(
            new JsonObject { ["revisionName"] = "api--v6", ["weight"] = 90 },
            new JsonObject { ["revisionName"] = "api--v7", ["weight"] = 10, ["label"] = "candidate" });

        (await DiffAsync(config, manifest, path, List(app))).Kind.ShouldBe(DiffKind.Unchanged);
    }

    [Fact]
    public async Task AnAppWithoutTheTags_IsChanged_SoTheNextApplyRecordsThem()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, _) = await DeployedAsync(dir);

        var entry = await DiffAsync(config, manifest, path, List(AzureApp(tags: new JsonObject { ["deployify-managed-by"] = "deployify" })));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Reason!.ShouldContain("no record");
    }

    [Fact]
    public async Task ARolledBackApp_IsChanged_ButNotOutsideDeployify()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);
        tags[AcaFingerprint.SpecTag] = AcaFingerprint.RolledBack;

        var entry = await DiffAsync(config, manifest, path, List(AzureApp(tags: Tags(tags))));

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Reason.ShouldBe("rolled back to an earlier revision");
    }

    [Fact]
    public async Task WhenAzureCantBeAsked_EveryAppIsUnknown_NeverNewOrRemoved()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(1, "", "ERROR: (AuthorizationFailed) The client has no rights."));

        var plan = await Target(fake).PlanAsync(AcaFixtures.SimpleManifest(), config, dir.Path, Ct);

        plan.ToCreate.ShouldBeEmpty();
        plan.ToDelete.ShouldBeEmpty();
        plan.Unknown.Count.ShouldBe(3);
        plan.Unknown.ShouldAllBe(u => u.Reason.Contains("AuthorizationFailed"));
        plan.IsUpToDate.ShouldBeFalse();
    }

    [Fact]
    public async Task AResourceGroupThatDoesntExistYet_HoldsNoApps()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(3, "", "(ResourceGroupNotFound) Resource group 'test-rg' could not be found."));

        var plan = await Target(fake).PlanAsync(AcaFixtures.SimpleManifest(), AcaFixtures.AcaConfig(), dir.Path, Ct);

        plan.ToCreate.Count.ShouldBe(3);
        plan.Unknown.ShouldBeEmpty();
    }

    [Fact]
    public async Task PlanAndDiff_Agree()
    {
        using var dir = new AcaFixtures.TempDir();
        var (config, manifest, path, tags) = await DeployedAsync(dir);
        var other = AzureApp(tags: new JsonObject { ["deployify-managed-by"] = "deployify", ["deployify-env"] = "prod" });
        other["name"] = "old";
        var fake = new FakeProcessRunner().When(["containerapp", "list"],
            Ok(List(AzureApp("myregistry.azurecr.io/myapp/api:hotfix", Tags(tags)), other)));

        var plan = await Target(fake).PlanAsync(manifest, config, path, Ct);

        plan.ToUpdate.ShouldBe(["api"]);
        plan.ToDelete.ShouldBe(["old"]);
    }

    // ── A failed list is never "no apps" ──────────────────────────────────────

    [Fact]
    public async Task Deploy_WhenTheListFails_FailsInsteadOfCreatingAnAppThatMayExist()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(1, "", "ERROR: Gateway timeout"));
        var client = new AcaCliClient(new AcaTargetConfig { ResourceGroup = "test-rg" }, NullLogger.Instance, fake);

        var ex = await Should.ThrowAsync<System.InvalidOperationException>(() => client.DeployAppAsync("api.json", "api", Ct));

        ex.Message.ShouldContain("Gateway timeout");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("create") || c.Args.Contains("update"));
    }

    // ── Rollback ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Rollback_RecordsThatTheAppNoLongerRunsTheCurrentSpec()
    {
        var shows = 0;
        var fake = new FakeProcessRunner()
            .When(spec => spec.Args.Contains("containerapp") && spec.Args.Contains("show") && !spec.Args.Contains("revision"),
                _ => Ok(++shows == 1
                    ? """{"name":"api","properties":{"latestRevisionName":"api--v2","latestReadyRevisionName":"api--v2"}}"""
                    : AzureApp().ToJsonString()));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "api--v1" };

        await Target(fake).RestoreAsync(AcaFixtures.AcaConfig(), snapshot, Ct);

        fake.Calls.ShouldContain(c => c.Args.Contains("copy"));
        var tag = fake.Single("resource", "tag").Args;
        tag.ShouldContain($"{AcaFingerprint.SpecTag}={AcaFingerprint.RolledBack}");
        tag.ShouldContain(t => t.StartsWith(AcaFingerprint.LiveTag + "="));
    }

    // ── The hashes ────────────────────────────────────────────────────────────

    [Fact]
    public void SpecHash_LeavesOutInlineSecretValuesAndTraffic()
    {
        static string Spec(string secret, int weight) => """
            {"name":"api","properties":{"configuration":{"secrets":[{"name":"db","value":"SECRET"}],
             "ingress":{"targetPort":8080,"traffic":[{"latestRevision":true,"weight":WEIGHT}]}},
             "template":{"containers":[{"name":"api","image":"api:1"}]}}}
            """.Replace("SECRET", secret).Replace("WEIGHT", weight.ToString(System.Globalization.CultureInfo.InvariantCulture));

        AcaFingerprint.Spec(Spec("one", 100)).ShouldBe(AcaFingerprint.Spec(Spec("two", 0)));
        AcaFingerprint.Spec(Spec("one", 100)).ShouldNotBe(AcaFingerprint.Spec(Spec("one", 100).Replace("api:1", "api:2")));
    }

    [Fact]
    public void LiveHash_IgnoresTheOrderOfEnvVarsAndKeys()
    {
        static System.Text.Json.JsonElement App(string env)
            => System.Text.Json.JsonDocument.Parse("""{"properties":{"template":{"containers":[{"image":"a","name":"api","env":ENV}]}}}""".Replace("ENV", env)).RootElement;

        AcaFingerprint.Live(App("""[{"name":"A","value":"1"},{"name":"B","secretRef":"b"}]"""))
            .ShouldBe(AcaFingerprint.Live(App("""[{"secretRef":"b","name":"B"},{"value":"1","name":"A"}]""")));
        AcaFingerprint.Live(App("""[{"name":"A","value":"1"}]"""))
            .ShouldNotBe(AcaFingerprint.Live(App("""[{"name":"A","value":"2"}]""")));
    }
}
