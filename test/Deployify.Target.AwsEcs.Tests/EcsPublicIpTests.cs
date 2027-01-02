using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>Whether tasks get a public IP (<c>ecs.assignPublicIp</c>).</summary>
public sealed class EcsPublicIpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EcsTargetConfig Cfg(EcsLaunchType launchType, bool? assignPublicIp) => new()
    {
        ClusterName = "c", LaunchType = launchType, AssignPublicIp = assignPublicIp,
        SubnetIds = ["subnet-a"], SecurityGroupIds = ["sg-1"]
    };

    private static string Network(EcsTargetConfig cfg) => new EcsCliClient(cfg, NullLogger.Instance, new FakeProcessRunner()).BuildNetworkConfig();

    [Theory]
    [InlineData(EcsLaunchType.Fargate, false, "DISABLED")]
    [InlineData(EcsLaunchType.Fargate, true, "ENABLED")]
    [InlineData(EcsLaunchType.Ec2, false, "DISABLED")]
    public void TheSetting_DecidesThePublicIp(EcsLaunchType launchType, bool assign, string expected)
        => Network(Cfg(launchType, assign)).ShouldBe($"awsvpcConfiguration={{subnets=[subnet-a],securityGroups=[sg-1],assignPublicIp={expected}}}");

    [Fact]
    public void Unset_OnFargate_KeepsThePublicIpOfEarlierVersions()
        => Network(Cfg(EcsLaunchType.Fargate, null)).ShouldEndWith("assignPublicIp=ENABLED}");

    [Fact]
    public void Unset_OnEc2_GivesNoPublicIp_WhichEcsDoesNotAllowThere()
        => Network(Cfg(EcsLaunchType.Ec2, null)).ShouldEndWith("assignPublicIp=DISABLED}");

    [Fact]
    public void True_OnEc2_StopsTheRun()
        => Should.Throw<InvalidOperationException>(() => Network(Cfg(EcsLaunchType.Ec2, true)))
            .Message.ShouldContain("ecs.assignPublicIp can't be true with the Ec2 launch type");

    [Fact]
    public async Task ARunOnceTask_GetsTheSameSetting()
    {
        var fake = new FakeProcessRunner()
            .When(["run-task"], new ProcessResult(0, """{"tasks":[{"taskArn":"arn:aws:ecs:us-east-1:1:task/c/abc"}]}""", ""));

        await new EcsCliClient(Cfg(EcsLaunchType.Fargate, false), NullLogger.Instance, fake).RunTaskAsync("arn:td:1", "deployify-job/migrate", Ct);

        var args = fake.Single("run-task").Args.ToList();
        args[args.IndexOf("--network-configuration") + 1].ShouldEndWith("assignPublicIp=DISABLED}");
    }
}
