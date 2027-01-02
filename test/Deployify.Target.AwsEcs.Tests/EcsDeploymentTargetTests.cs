using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

public sealed class EcsDeploymentTargetTests
{
    private static EcsDeploymentTarget Target()
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance);

    [Fact]
    public void TargetType_IsAwsEcs()
    {
        Target().TargetType.ShouldBe(DeploymentTargetType.AwsEcs);
    }

    [Fact]
    public void DisplayName_ContainsEcs()
    {
        Target().DisplayName.ToLower().ShouldContain("ecs");
    }

    // ── GenerateAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task GenerateAsync_WritesOneFilePerService()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();

        var paths = await Target().GenerateAsync(EcsFixtures.SimpleManifest(), config, dir.Path, TestContext.Current.CancellationToken);

        paths.Count.ShouldBe(3);
        foreach (var p in paths)
        {
            File.Exists(p).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task GenerateAsync_ProducesTaskDefJsonFiles()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();

        await Target().GenerateAsync(EcsFixtures.SimpleManifest(), config, dir.Path, TestContext.Current.CancellationToken);

        Directory.GetFiles(dir.Path, "*.taskdef.json").Length.ShouldBe(3);
    }

    // ── ValidateAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ValidateAsync_ReturnsOneResultPerService_AndOneForTheSettings()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();

        var results = await Target().ValidateAsync(EcsFixtures.SimpleManifest(), config, dir.Path, TestContext.Current.CancellationToken);

        results.Count.ShouldBe(4);
        results[0].ArtifactName.ShouldBe("targetConfig.ecs");
    }

    [Fact]
    public async Task ValidateAsync_ResultsAreValid_ForWellFormedManifest()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfigWithSubnets();

        var results = await Target().ValidateAsync(EcsFixtures.SimpleManifest(), config, dir.Path, TestContext.Current.CancellationToken);

        foreach (var r in results)
        {
            r.IsValid.ShouldBeTrue();
        }
    }

    // ── PlanAsync ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task PlanAsync_WritesTaskDefinitionsBeforeDiffingCluster()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();

        // Plan will fail to reach AWS but files should be written first
        try
        {
            await Target().PlanAsync(EcsFixtures.SimpleManifest(), config, dir.Path, TestContext.Current.CancellationToken);
        }
        catch
        {
            /* cluster unreachable in CI */
        }

        Directory.GetFiles(dir.Path, "*.taskdef.json").Length.ShouldBe(3);
    }

    // ── ApplyAsync ────────────────────────────────────────────────────────────

    [Fact]
    public async Task ApplyAsync_WritesTheTaskDefinitions_ItRegisters_WithoutAPlanFirst()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], new ProcessResult(0, """{"clusters":[{"status":"ACTIVE"}]}""", ""))
            .When(["register-task-definition"], new ProcessResult(0, """{"taskDefinition":{"taskDefinitionArn":"arn:td/x:1"}}""", ""))
            .When(["list-services"], new ProcessResult(0, """{"serviceArns":[]}""", ""))
            .When(["create-service"], new ProcessResult(0, """{"service":{"serviceArn":"arn:svc/x"}}""", ""));
        var config = EcsFixtures.EcsConfigWithSubnets();
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

        var results = await target.ApplyAsync(EcsFixtures.SimpleManifest(), NoWait(config), dir.Path, TestContext.Current.CancellationToken);

        results.Count.ShouldBe(3);
        results.ShouldAllBe(r => r.Success);
        Directory.GetFiles(dir.Path, "*.taskdef.json").Length.ShouldBe(3);
    }

    [Fact]
    public async Task ApplyAsync_RegistersWhatThisRunGenerated_NotAStaleFileFromAnEarlierPlan()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-services"], new ProcessResult(0, """{"services":[],"failures":[]}""", ""))
            .When(["describe-clusters"], new ProcessResult(0, """{"clusters":[{"status":"ACTIVE"}]}""", ""))
            .When(spec => spec.Args.Contains("register-task-definition"), spec =>
            {
                var file = spec.Args[spec.Args.ToList().IndexOf("--cli-input-json") + 1]["file://".Length..];
                File.ReadAllText(file).ShouldContain("NEW_SETTING");
                return new ProcessResult(0, """{"taskDefinition":{"taskDefinitionArn":"arn:td/myapp:2"}}""", "");
            })
            .When(["list-services"], new ProcessResult(0, """{"serviceArns":[]}""", ""))
            .When(["create-service"], new ProcessResult(0, """{"service":{"serviceArn":"arn:svc/myapp"}}""", ""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };
        var manifest = EcsFixtures.SingleService("myapp");
        await target.PlanAsync(manifest, NoWait(EcsFixtures.EcsConfigWithSubnets()), dir.Path, TestContext.Current.CancellationToken);

        var changed = NoWait(EcsFixtures.EcsConfigWithSubnets());
        changed.ServiceOverrides["myapp"] = new ServiceOverride { Env = new() { ["NEW_SETTING"] = "1" } };
        var results = await target.ApplyAsync(manifest, changed, dir.Path, TestContext.Current.CancellationToken);

        results.Single().Success.ShouldBeTrue(results.Single().Error);
        fake.Single("register-task-definition").ShouldNotBeNull();
    }

    private static EnvironmentConfig NoWait(EnvironmentConfig config)
    {
        var ecs = System.Text.Json.JsonSerializer.Deserialize<EcsTargetConfig>(((System.Text.Json.JsonElement)config.TargetConfig["ecs"]!).GetRawText())!;
        ecs.WaitForStable = false;
        config.TargetConfig["ecs"] = System.Text.Json.JsonSerializer.SerializeToElement(ecs);
        return config;
    }

    // ── Explain ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Explain_ReturnsOneExplanationPerService()
    {
        var config = EcsFixtures.EcsConfig();
        var explanations = await Target().ExplainAsync(EcsFixtures.SimpleManifest(), config, TestContext.Current.CancellationToken);
        explanations.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Explain_SetsServiceNames()
    {
        var config = EcsFixtures.EcsConfig();
        var explanations = await Target().ExplainAsync(EcsFixtures.SimpleManifest(), config, TestContext.Current.CancellationToken);
        explanations.Select(e => e.Name).ShouldBe(["api", "worker", "redis"], ignoreOrder: true);
    }

    [Fact]
    public async Task Explain_AdditionalInfo_ContainsClusterAndRegion()
    {
        var config = EcsFixtures.EcsConfig(region: "eu-west-1", cluster: "prod-cluster");
        var explanations = await Target().ExplainAsync(EcsFixtures.SingleService("api"), config, TestContext.Current.CancellationToken);

        var info = explanations[0].AdditionalInfo;
        info["cluster"].ShouldBe("prod-cluster");
        info["region"].ShouldBe("eu-west-1");
    }

    [Fact]
    public async Task Explain_AdditionalInfo_ContainsLaunchType()
    {
        var config = EcsFixtures.EcsConfig();
        var explanations = await Target().ExplainAsync(EcsFixtures.SingleService("api"), config, TestContext.Current.CancellationToken);
        explanations[0].AdditionalInfo["launchType"].ShouldBe("Fargate");
    }

    [Fact]
    public async Task Explain_PopulatesPorts()
    {
        var config = EcsFixtures.EcsConfig();
        var explanations = await Target().ExplainAsync(EcsFixtures.SingleService("api", "project.v0", 8080), config, TestContext.Current.CancellationToken);
        explanations[0].Ports.ShouldContain(p => p.Contains("8080"));
    }

    // ── GetDependencies ───────────────────────────────────────────────────────

    [Fact]
    public async Task GetDependencies_ReturnsDependencyEdges()
    {
        var config = EcsFixtures.EcsConfig();
        var deps = await Target().GetDependenciesAsync(EcsFixtures.SimpleManifest(), config, TestContext.Current.CancellationToken);
        deps.ShouldContain(d => d.From == "api" && d.To == "worker");
    }

    [Fact]
    public async Task GetDependencies_ReturnsEmpty_WhenNoDependencies()
    {
        var config = EcsFixtures.EcsConfig();
        var deps = await Target().GetDependenciesAsync(EcsFixtures.SingleService("api"), config, TestContext.Current.CancellationToken);
        deps.ShouldBeEmpty();
    }
}
