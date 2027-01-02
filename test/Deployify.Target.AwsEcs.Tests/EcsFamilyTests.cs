using System.Linq;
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

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>Task definition families are per environment, because families belong to the whole account and region.</summary>
public sealed class EcsFamilyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private static EnvironmentConfig Env(string name, string cluster)
    {
        var config = EcsFixtures.EcsConfig(cluster: cluster);
        config.Name = name;
        return config;
    }

    [Fact]
    public void TwoEnvironments_InOneAccount_GetDifferentFamilies()
    {
        var staging = new EcsTargetConfig { ClusterName = "apps", DeployifyEnvironment = "staging" };
        var prod = new EcsTargetConfig { ClusterName = "apps", DeployifyEnvironment = "prod" };

        EcsTaskDefinitionGenerator.Family(staging, "api").ShouldBe("apps-staging-api");
        EcsTaskDefinitionGenerator.Family(prod, "api").ShouldBe("apps-prod-api");
    }

    [Fact]
    public void WithoutAnEnvironmentName_TheFamilyIsClusterAndService()
        => EcsTaskDefinitionGenerator.Family(new EcsTargetConfig { ClusterName = "apps" }, "api").ShouldBe("apps-api");

    [Fact]
    public void TheFamilyPrefix_CanBeSet()
        => EcsTaskDefinitionGenerator.Family(
                new EcsTargetConfig { ClusterName = "apps", DeployifyEnvironment = "prod", TaskDefinitionFamilyPrefix = "shop-live" }, "api")
            .ShouldBe("shop-live-api");

    [Fact]
    public void CharactersEcsDoesNotAllowInAFamily_BecomeHyphens_AndItIsCutTo255()
    {
        var cfg = new EcsTargetConfig { ClusterName = "apps", DeployifyEnvironment = "pr/42.x" };

        EcsTaskDefinitionGenerator.Family(cfg, "api").ShouldBe("apps-pr-42-x-api");
        EcsTaskDefinitionGenerator.Family(cfg, new string('a', 300)).Length.ShouldBe(255);
    }

    [Fact]
    public async Task DestroyingOneEnvironment_OnlyDeregistersItsOwnFamily()
    {
        var fake = new FakeProcessRunner()
            .When(["list-task-definitions"], Ok("""
                {"taskDefinitionArns":[
                  "arn:aws:ecs:us-east-1:1:task-definition/apps-staging-api:3",
                  "arn:aws:ecs:us-east-1:1:task-definition/apps-prod-api:9",
                  "arn:aws:ecs:us-east-1:1:task-definition/api:2"]}
                """))
            .When(["get-parameters-by-path"], Ok("[]"));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

        await target.DeleteServiceAsync(Env("staging", "apps"), "api", new DeleteOptions(), Ct);

        var list = fake.Single("list-task-definitions").Args.ToList();
        list[list.IndexOf("--family-prefix") + 1].ShouldBe("apps-staging-api");
        fake.Calls.Where(c => c.Args.Contains("deregister-task-definition"))
            .Select(c => c.Args[c.Args.ToList().IndexOf("--task-definition") + 1])
            .ShouldBe(["arn:aws:ecs:us-east-1:1:task-definition/apps-staging-api:3"]);
    }

    [Fact]
    public async Task Diff_ReportsAServiceStillOnTheOldSharedFamily_AsChanged()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["list-services"], Ok("""{"serviceArns":["arn:aws:ecs:us-east-1:1:service/apps/myapp"]}"""))
            .When(["describe-services"], Ok("""{"services":[{"serviceName":"myapp","serviceArn":"arn:aws:ecs:us-east-1:1:service/apps/myapp","status":"ACTIVE","taskDefinition":"arn:aws:ecs:us-east-1:1:task-definition/myapp:4"}],"failures":[]}"""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

        var diff = await target.DiffAsync(EcsFixtures.SingleService("myapp"), Env("prod", "apps"), dir.Path, Ct);

        diff.Single(d => d.ServiceName == "myapp").Kind.ShouldBe(DiffKind.Changed);
    }
}
