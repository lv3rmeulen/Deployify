using System.Collections.Generic;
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

/// <summary>A deploy leaves an existing service's task count alone unless the service sets one.</summary>
public sealed class EcsTaskCountTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private static async Task<FakeProcessRunner> DeployAsync(AspireManifest manifest, EnvironmentConfig config, bool exists)
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], Ok("""{"clusters":[{"status":"ACTIVE"}]}"""))
            .When(["register-task-definition"], Ok("""{"taskDefinition":{"taskDefinitionArn":"arn:td/api:2"}}"""))
            .When(["list-services"], Ok(exists ? """{"serviceArns":["arn:aws:ecs:us-east-1:1:service/test-cluster/api"]}""" : """{"serviceArns":[]}"""))
            .When(["update-service"], Ok("""{"service":{"serviceArn":"arn:svc/api"}}"""))
            .When(["create-service"], Ok("""{"service":{"serviceArn":"arn:svc/api"}}"""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };
        await target.PlanAsync(manifest, config, dir.Path, Ct);
        (await target.ApplyServiceAsync(manifest, config, dir.Path, "api", Ct)).Success.ShouldBeTrue();
        return fake;
    }

    [Fact]
    public async Task AnExistingService_KeepsItsTaskCount_WhenOnlyTheDefaultGivesOne()
    {
        var fake = await DeployAsync(EcsFixtures.SingleService("api"), EcsFixtures.EcsConfigWithSubnets(), exists: true);

        fake.Single("update-service").Args.ShouldNotContain("--desired-count");
    }

    [Fact]
    public async Task ANewService_StartsWithTheDefaultCount()
    {
        var fake = await DeployAsync(EcsFixtures.SingleService("api"), EcsFixtures.EcsConfigWithSubnets(), exists: false);

        var args = fake.Single("create-service").Args.ToList();
        args[args.IndexOf("--desired-count") + 1].ShouldBe("1");
    }

    [Fact]
    public async Task AServiceCount_IsSetOnEveryDeploy()
    {
        var config = EcsFixtures.EcsConfigWithSubnets();
        config.ServiceOverrides["api"] = new ServiceOverride { Count = 3 };

        var fake = await DeployAsync(EcsFixtures.SingleService("api"), config, exists: true);

        var args = fake.Single("update-service").Args.ToList();
        args[args.IndexOf("--desired-count") + 1].ShouldBe("3");
    }

    [Fact]
    public async Task ReplicasFromTheAppHost_AreSetOnEveryDeploy()
    {
        var fake = await DeployAsync(EcsFixtures.SingleService("api").WithReplicas("api", 2), EcsFixtures.EcsConfigWithSubnets(), exists: true);

        var args = fake.Single("update-service").Args.ToList();
        args[args.IndexOf("--desired-count") + 1].ShouldBe("2");
    }
}
