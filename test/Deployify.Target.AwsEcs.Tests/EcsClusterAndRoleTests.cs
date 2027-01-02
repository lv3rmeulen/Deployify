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

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>The execution role apply falls back to, and the cluster apply creates.</summary>
public sealed class EcsClusterAndRoleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private const string ActiveCluster = """{"clusters":[{"clusterName":"test-cluster","status":"ACTIVE"}],"failures":[]}""";

    private static EcsDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

    /// <summary>An AWS that deploys one service, and keeps the task definition it was asked to register.</summary>
    private static FakeProcessRunner Aws(string clusters, ProcessResult getRole, JsonDocument?[] registered)
        => new FakeProcessRunner()
            .When(["describe-clusters"], Ok(clusters))
            .When(["create-cluster"], Ok("""{"cluster":{"status":"ACTIVE"}}"""))
            .When(["get-role"], getRole)
            .When(spec => spec.Args.Contains("register-task-definition"), spec =>
            {
                var file = spec.Args[spec.Args.ToList().IndexOf("--cli-input-json") + 1]["file://".Length..];
                registered[0] = JsonDocument.Parse(File.ReadAllText(file));
                return Ok("""{"taskDefinition":{"taskDefinitionArn":"arn:aws:ecs:us-east-1:1:task-definition/test-cluster-myapp:1"}}""");
            })
            .When(["list-services"], Ok("""{"serviceArns":[]}"""))
            .When(["create-service"], Ok("""{"service":{"serviceArn":"arn:svc/myapp"}}"""));

    private static EnvironmentConfig NoWait(EnvironmentConfig config)
    {
        var ecs = JsonSerializer.Deserialize<EcsTargetConfig>(((JsonElement)config.TargetConfig["ecs"]!).GetRawText())!;
        ecs.WaitForStable = false;
        config.TargetConfig["ecs"] = JsonSerializer.SerializeToElement(ecs);
        return config;
    }

    private static async Task<DeploymentResult> ApplyAsync(FakeProcessRunner fake, EnvironmentConfig config)
    {
        using var dir = new EcsFixtures.TempDir();
        var manifest = EcsFixtures.SingleService("myapp");
        var target = Target(fake);
        await target.PlanAsync(manifest, config, dir.Path, Ct);
        return (await target.ApplyAsync(manifest, config, dir.Path, Ct)).Single();
    }

    [Fact]
    public async Task WithoutAnExecutionRole_TheAccountsEcsTaskExecutionRoleIsUsed()
    {
        var registered = new JsonDocument?[1];
        var fake = Aws(ActiveCluster, Ok("""{"Role":{"RoleName":"ecsTaskExecutionRole","Arn":"arn:aws:iam::1:role/ecsTaskExecutionRole"}}"""), registered);

        var result = await ApplyAsync(fake, NoWait(EcsFixtures.EcsConfig()));

        result.Success.ShouldBeTrue(result.Error);
        fake.Single("get-role").Args.ShouldContain("ecsTaskExecutionRole");
        registered[0]!.RootElement.GetProperty("executionRoleArn").GetString().ShouldBe("arn:aws:iam::1:role/ecsTaskExecutionRole");
    }

    [Fact]
    public async Task WithoutAnExecutionRole_AndNoEcsTaskExecutionRole_TheDeployStopsWithWhatToDo()
    {
        var fake = Aws(ActiveCluster,
            new ProcessResult(254, "", "An error occurred (NoSuchEntity) when calling the GetRole operation: The role with name ecsTaskExecutionRole cannot be found."),
            new JsonDocument?[1]);

        var result = await ApplyAsync(fake, NoWait(EcsFixtures.EcsConfig()));

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("ecs.executionRoleArn isn't set, and the account has no role named ecsTaskExecutionRole");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("register-task-definition"));
    }

    [Fact]
    public async Task AConfiguredExecutionRole_IsNotLookedUp()
    {
        var registered = new JsonDocument?[1];
        var fake = Aws(ActiveCluster, Ok("{}"), registered);

        var result = await ApplyAsync(fake, NoWait(EcsFixtures.EcsConfigWithSubnets()));

        result.Success.ShouldBeTrue(result.Error);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("get-role"));
        registered[0]!.RootElement.GetProperty("executionRoleArn").GetString().ShouldBe("arn:aws:iam::123456789:role/ecsTaskExecutionRole");
    }

    [Fact]
    public async Task AMissingCluster_IsCreated_TaggedAsDeployifys()
    {
        var fake = Aws("""{"clusters":[],"failures":[{"reason":"MISSING"}]}""", Ok("{}"), new JsonDocument?[1]);
        var config = NoWait(EcsFixtures.EcsConfigWithSubnets());
        config.Name = "prod";

        var result = await ApplyAsync(fake, config);

        result.Success.ShouldBeTrue(result.Error);
        var create = fake.Single("create-cluster").Args.ToList();
        create[create.IndexOf("--cluster-name") + 1].ShouldBe("test-cluster");
        create.ShouldContain("key=deployify-managed-by,value=deployify");
        create.ShouldContain("key=deployify-env,value=prod");
        fake.Calls.FindIndex(c => c.Args.Contains("create-cluster"))
            .ShouldBeLessThan(fake.Calls.FindIndex(c => c.Args.Contains("create-service")));
    }

    [Fact]
    public async Task AnInactiveCluster_IsCreatedAgain()
    {
        var fake = Aws("""{"clusters":[{"clusterName":"test-cluster","status":"INACTIVE"}]}""", Ok("{}"), new JsonDocument?[1]);

        await ApplyAsync(fake, NoWait(EcsFixtures.EcsConfigWithSubnets()));

        fake.Single("create-cluster").ShouldNotBeNull();
    }

    [Fact]
    public async Task AnActiveCluster_IsLeftAlone()
    {
        var fake = Aws(ActiveCluster, Ok("{}"), new JsonDocument?[1]);

        await ApplyAsync(fake, NoWait(EcsFixtures.EcsConfigWithSubnets()));

        fake.Calls.ShouldNotContain(c => c.Args.Contains("create-cluster"));
    }

    [Fact]
    public async Task Ping_SaysApplyCreatesAMissingCluster()
    {
        var fake = new FakeProcessRunner().When(["describe-clusters"], Ok("""{"clusters":[],"failures":[]}"""));

        var (ok, error) = await new EcsCliClient(new EcsTargetConfig { ClusterName = "shop" }, NullLogger.Instance, fake).PingAsync(Ct);

        ok.ShouldBeFalse();
        error.ShouldBe("ECS cluster 'shop' not found in us-east-1; apply creates it.");
    }
}
