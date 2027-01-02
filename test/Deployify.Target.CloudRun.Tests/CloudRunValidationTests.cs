using System.Linq;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>Settings Cloud Run turns down, which validate reports before an apply fails on them.</summary>
public sealed class CloudRunValidationTests
{
    private static CloudRunService Service(string name = "api", string cpu = "1", int min = 0, int max = 3)
        => new() { Name = name, Cpu = cpu, MinInstances = min, MaxInstances = max };

    private static CloudRunTargetConfig Cfg() => new() { ProjectId = "shop" };

    [Fact]
    public void TheDefaults_AreFine()
        => CloudRunDeploymentTarget.Problems(Service(), Cfg()).ShouldBeEmpty();

    [Theory]
    [InlineData("1api")]
    [InlineData("api-")]
    [InlineData("api_1")]
    [InlineData("a-service-name-that-is-far-too-long-for-cloud-run-to-take")]
    public void ANameCloudRunDoesntTake_IsAProblem(string name)
        => CloudRunDeploymentTarget.Problems(Service(name), Cfg()).ShouldHaveSingleItem().ShouldContain("starting with a letter");

    [Fact]
    public void WithAPrefix_TheNameIsMadeValid()
        => CloudRunDeploymentTarget.Problems(Service("1api"), new CloudRunTargetConfig { ServicePrefix = "pr-1" }).ShouldBeEmpty();

    [Theory]
    [InlineData("500m", null, true)]
    [InlineData("0.5", 80, true)]
    [InlineData("500m", 1, false)]
    [InlineData("1000m", null, false)]
    [InlineData("2", null, false)]
    public void LessThanOneCpu_NeedsOneRequestAtATime(string cpu, int? concurrency, bool problem)
    {
        var cfg = Cfg();
        cfg.Concurrency = concurrency;

        CloudRunDeploymentTarget.Problems(Service(cpu: cpu), cfg).Any(p => p.Contains("cloudrun.concurrency to 1")).ShouldBe(problem);
    }

    [Fact]
    public void AnUnknownIngress_IsAProblem()
    {
        var cfg = Cfg();
        cfg.InternalIngress = "private";

        CloudRunDeploymentTarget.Problems(Service(), cfg).ShouldHaveSingleItem().ShouldContain("internal-and-cloud-load-balancing");
    }

    [Fact]
    public void AnUnknownEgress_IsAProblem_WithAVpc()
    {
        var cfg = Cfg();
        cfg.VpcEgress = "everything";
        CloudRunDeploymentTarget.Problems(Service(), cfg).ShouldBeEmpty(); // no VPC: not used

        cfg.Network = "default";
        CloudRunDeploymentTarget.Problems(Service(), cfg).ShouldHaveSingleItem().ShouldContain("all-traffic");
    }

    [Theory]
    [InlineData(0, 0, "must be 1 or more")]
    [InlineData(5, 3, "at least 5 instances but at most 3")]
    public void InstanceCounts_CloudRunTurnsDown_AreProblems(int min, int max, string message)
        => CloudRunDeploymentTarget.Problems(Service(min: min, max: max), Cfg()).ShouldHaveSingleItem().ShouldContain(message);
}
