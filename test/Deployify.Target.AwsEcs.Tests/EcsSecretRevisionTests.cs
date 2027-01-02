using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>SSM secrets kept as revisions, so each task definition revision reads the values it was registered with.</summary>
public sealed class EcsSecretRevisionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly EcsTargetConfig Cfg = new() { ClusterName = "shop" };

    private static Dictionary<string, string> Secrets(string password) => new() { ["DB_PASSWORD"] = password, ["API_KEY"] = "k" };

    private static FakeSsm With(params (string Name, string Value)[] parameters)
    {
        var ssm = new FakeSsm();
        foreach (var (name, value) in parameters)
        {
            ssm.Parameters[name] = (value, 1);
        }

        return ssm;
    }

    [Fact]
    public async Task TheFirstDeploy_WritesRevision1()
    {
        var ssm = new FakeSsm();

        var (revision, _) = await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("one"), new HashSet<int>(), Ct);

        revision.ShouldBe(1);
        ssm.Parameters.Keys.Order().ShouldBe(["/deployify/shop/api/r1/API_KEY", "/deployify/shop/api/r1/DB_PASSWORD"]);
    }

    [Fact]
    public async Task NewValues_GoToANewRevision_AndTheOldOneStaysAsItWas()
    {
        var ssm = With(("/deployify/shop/api/r1/DB_PASSWORD", "one"), ("/deployify/shop/api/r1/API_KEY", "k"));

        var (revision, _) = await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("two"), new HashSet<int>(), Ct);

        revision.ShouldBe(2);
        ssm.Parameters["/deployify/shop/api/r1/DB_PASSWORD"].Value.ShouldBe("one");
        ssm.Parameters["/deployify/shop/api/r2/DB_PASSWORD"].Value.ShouldBe("two");
    }

    [Fact]
    public async Task ValuesARevisionAlreadyHolds_ReuseIt_WithoutWriting()
    {
        var ssm = With(
            ("/deployify/shop/api/r1/DB_PASSWORD", "one"), ("/deployify/shop/api/r1/API_KEY", "k"),
            ("/deployify/shop/api/r2/DB_PASSWORD", "two"), ("/deployify/shop/api/r2/API_KEY", "k"));

        var (revision, versions) = await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("one"), new HashSet<int>(), Ct);

        revision.ShouldBe(1);
        versions.Keys.Order().ShouldBe(["API_KEY", "DB_PASSWORD"]);
        ssm.Puts.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARevisionWithAnotherSetOfKeys_IsNotReused()
    {
        var ssm = With(("/deployify/shop/api/r1/DB_PASSWORD", "one"));

        var (revision, _) = await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("one"), new HashSet<int>(), Ct);

        revision.ShouldBe(2);
    }

    [Fact]
    public async Task ParametersOfEarlierVersions_AreRevision0_ReusedButNeverWritten()
    {
        var ssm = With(("/deployify/shop/api/DB_PASSWORD", "one"), ("/deployify/shop/api/API_KEY", "k"));

        (await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("one"), new HashSet<int>(), Ct)).Revision.ShouldBe(0);
        (await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", Secrets("two"), new HashSet<int>(), Ct)).Revision.ShouldBe(1);
        ssm.Parameters["/deployify/shop/api/DB_PASSWORD"].Value.ShouldBe("one");
    }

    [Fact]
    public async Task OnlyTheNewest5Revisions_AreKept_PlusAnyTheServiceStillRuns()
    {
        var ssm = new FakeSsm();
        for (var r = 1; r <= 6; r++)
        {
            ssm.Parameters[$"/deployify/shop/api/r{r}/DB_PASSWORD"] = ($"v{r}", 1);
        }

        var (revision, _) = await EcsSecretRevisions.StageAsync(
            ssm, Cfg, "api", new Dictionary<string, string> { ["DB_PASSWORD"] = "v7" }, new HashSet<int> { 1 }, Ct);

        revision.ShouldBe(7);
        ssm.Deletes.ShouldBe(["/deployify/shop/api/r2/DB_PASSWORD"]);
        ssm.Parameters.Keys.ShouldContain("/deployify/shop/api/r1/DB_PASSWORD");
    }

    [Fact]
    public async Task WhenTheRunningRevisionsAreUnknown_NothingIsDeleted()
    {
        var ssm = new FakeSsm();
        for (var r = 1; r <= 8; r++)
        {
            ssm.Parameters[$"/deployify/shop/api/r{r}/DB_PASSWORD"] = ($"v{r}", 1);
        }

        await EcsSecretRevisions.StageAsync(ssm, Cfg, "api", new Dictionary<string, string> { ["DB_PASSWORD"] = "new" }, inUse: null, Ct);

        ssm.Deletes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/deployify/shop/api/r12/DB_PASSWORD", 12)]
    [InlineData("/deployify/shop/api/DB_PASSWORD", 0)]
    [InlineData("arn:aws:ssm:us-east-1:1:parameter/deployify/shop/api/r3/DB_PASSWORD", 3)]
    [InlineData("/deployify/shop/api-gateway/r3/DB_PASSWORD", null)]
    [InlineData("/deployify/shop/web/r3/DB_PASSWORD", null)]
    [InlineData("arn:aws:secretsmanager:us-east-1:1:secret:deployify/shop/api-AbCdEf:DB_PASSWORD::v1", null)]
    public void RevisionOf_ReadsTheRevisionOfAValueFrom(string valueFrom, int? expected)
        => EcsSecretRevisions.RevisionOf(Cfg, "api", valueFrom).ShouldBe(expected);

    [Fact]
    public void Fill_NamesTheRevision_OrThePathOfEarlierVersionsFor0()
    {
        var json = """{"valueFrom":"/deployify/shop/api/@@deployify-secrets-rev@@/DB_PASSWORD"}""";

        EcsSecretRevisions.Fill(json, 4).ShouldBe("""{"valueFrom":"/deployify/shop/api/r4/DB_PASSWORD"}""");
        EcsSecretRevisions.Fill(json, 0).ShouldBe("""{"valueFrom":"/deployify/shop/api/DB_PASSWORD"}""");
    }

    // ── Through apply ────────────────────────────────────────────────────────

    private const string ManifestJson = """
        {
          "resources": {
            "pg-password": { "type": "parameter.v0", "value": "{pg-password.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } },
            "api": { "type": "container.v0", "image": "api:1", "env": { "DB_PASSWORD": "{pg-password.value}" } }
          }
        }
        """;

    [Fact]
    public async Task Apply_RegistersATaskDefinitionThatReadsTheNewRevision_AndKeepsTheOneTheServiceRuns()
    {
        using var dir = new EcsFixtures.TempDir();
        var manifest = System.Text.Json.JsonSerializer.Deserialize<Deployify.Core.Models.AspireManifest>(ManifestJson)!;
        var config = EcsFixtures.EcsConfigWithSubnets();
        config.Parameters["pg-password"] = "new-pw";
        string? registered = null;
        var names = string.Join(",", Enumerable.Range(1, 6).Select(r =>
            $$"""{"Name":"/deployify/test-cluster/api/r{{r}}/DB_PASSWORD","Value":"v{{r}}","Version":1}"""));
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], new ProcessResult(0, """{"clusters":[{"status":"ACTIVE"}]}""", ""))
            .When(["get-parameters-by-path"], new ProcessResult(0, $$"""{"Parameters":[{{names}}]}""", ""))
            .When(["put-parameter"], new ProcessResult(0, """{"Version":1}""", ""))
            .When(["describe-services"], new ProcessResult(0, """{"services":[{"status":"ACTIVE","taskDefinition":"arn:td/api:9","deployments":[{"status":"PRIMARY","taskDefinition":"arn:td/api:9"}]}]}""", ""))
            .When(["describe-task-definition"], new ProcessResult(0, """{"taskDefinition":{"containerDefinitions":[{"secrets":[{"name":"DB_PASSWORD","valueFrom":"/deployify/test-cluster/api/r2/DB_PASSWORD"}]}]}}""", ""))
            .When(spec => spec.Args.Contains("register-task-definition"), spec =>
            {
                registered = File.ReadAllText(spec.Args[spec.Args.ToList().IndexOf("--cli-input-json") + 1]["file://".Length..]);
                return new ProcessResult(0, """{"taskDefinition":{"taskDefinitionArn":"arn:td/api:10"}}""", "");
            })
            .When(["list-services"], new ProcessResult(0, """{"serviceArns":["arn:aws:ecs:us-east-1:1:service/test-cluster/api"]}""", ""))
            .When(["update-service"], new ProcessResult(0, """{"service":{"serviceArn":"arn:svc/api"}}""", ""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };
        await target.PlanAsync(manifest, config, dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(manifest, config, dir.Path, "api", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        registered.ShouldNotBeNull();
        registered.ShouldContain("/deployify/test-cluster/api/r7/DB_PASSWORD");
        registered.ShouldNotContain(EcsSecretRevisions.Placeholder);
        // r1 is the oldest and no deployment reads it; r2 is what the service runs now.
        var deleted = fake.Single("delete-parameters").Args;
        deleted.ShouldContain("/deployify/test-cluster/api/r1/DB_PASSWORD");
        deleted.ShouldNotContain("/deployify/test-cluster/api/r2/DB_PASSWORD");
    }

    [Fact]
    public async Task Capture_NoLongerRecordsParameterVersions()
    {
        var fake = new FakeProcessRunner()
            .When(["describe-services"], new ProcessResult(0, """{"services":[{"status":"ACTIVE","taskDefinition":"arn:td/api:9","desiredCount":2,"deployments":[]}]}""", ""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

        var snapshot = await target.CaptureAsync(new(), EcsFixtures.EcsConfig(), "api", Ct);

        snapshot.Data.Keys.ShouldBe(["desiredCount"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("get-parameters-by-path"));
    }
}
