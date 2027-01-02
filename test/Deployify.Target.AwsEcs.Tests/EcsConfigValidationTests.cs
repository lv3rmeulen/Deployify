using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>Settings ECS would refuse on apply, reported by validate.</summary>
public sealed class EcsConfigValidationTests
{
    private static EcsTargetConfig Cfg(int cpu = 256, int memory = 512, EcsLaunchType launchType = EcsLaunchType.Fargate, bool subnets = true)
        => new() { DefaultCpu = cpu, DefaultMemory = memory, LaunchType = launchType, SubnetIds = subnets ? ["subnet-a"] : [] };

    [Fact]
    public void AGoodConfig_HasNoErrors() => EcsConfigValidation.Errors(Cfg()).ShouldBeEmpty();

    [Fact]
    public void NoSubnets_IsAnError()
        => EcsConfigValidation.Errors(Cfg(subnets: false)).ShouldHaveSingleItem().ShouldStartWith("ecs.subnetIds is empty");

    [Theory]
    [InlineData(256, 512)]
    [InlineData(256, 2048)]
    [InlineData(1024, 8192)]
    [InlineData(4096, 30720)]
    [InlineData(8192, 20480)]
    [InlineData(16384, 122880)]
    public void MemoryFargateOffers_IsFine(int cpu, int memory) => EcsConfigValidation.Errors(Cfg(cpu, memory)).ShouldBeEmpty();

    [Theory]
    [InlineData(256, 4096, "it takes 512, 1024 or 2048 MiB.")]
    [InlineData(256, 1536, "it takes 512, 1024 or 2048 MiB.")]
    [InlineData(512, 512, "it takes 1024 to 4096 MiB in steps of 1024.")]
    [InlineData(8192, 18432, "it takes 16384 to 61440 MiB in steps of 4096.")]
    public void MemoryFargateDoesNotOffer_IsAnError(int cpu, int memory, string expected)
        => EcsConfigValidation.Errors(Cfg(cpu, memory)).ShouldHaveSingleItem().ShouldEndWith(expected);

    [Fact]
    public void ACpuFargateDoesNotOffer_IsAnError()
        => EcsConfigValidation.Errors(Cfg(cpu: 300)).ShouldHaveSingleItem().ShouldStartWith("ecs.defaultCpu is 300");

    [Fact]
    public void APublicIpOnEc2_IsAnError()
    {
        var cfg = Cfg(launchType: EcsLaunchType.Ec2);
        cfg.AssignPublicIp = true;

        EcsConfigValidation.Errors(cfg).ShouldHaveSingleItem().ShouldStartWith("ecs.assignPublicIp can't be true with the Ec2 launch type");
    }

    [Fact]
    public void OnEc2_AnyCpuAndMemoryGo() => EcsConfigValidation.Errors(Cfg(300, 700, EcsLaunchType.Ec2)).ShouldBeEmpty();
}
