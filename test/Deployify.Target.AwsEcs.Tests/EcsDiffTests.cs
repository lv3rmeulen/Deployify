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

/// <summary>diff and plan compare the task definition file with the one each service was deployed from.</summary>
public sealed class EcsDiffTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private static EcsDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

    private static EnvironmentConfig Config(string plain = "hello")
    {
        var config = EcsFixtures.EcsConfigWithSubnets();
        config.Name = "prod";
        config.ServiceOverrides["myapp"] = new ServiceOverride { Env = new Dictionary<string, string> { ["GREETING"] = plain } };
        return config;
    }

    private static FakeProcessRunner Running(string? spec)
    {
        var tags = spec is null ? "[]" : $$"""[{"key":"deployify-spec","value":"{{spec}}"}]""";
        return new FakeProcessRunner()
            .When(["describe-services"], Ok($$"""
                {"services":[{"serviceName":"myapp","serviceArn":"arn:aws:ecs:us-east-1:1:service/test-cluster/myapp","status":"ACTIVE",
                  "taskDefinition":"arn:aws:ecs:us-east-1:1:task-definition/myapp:3","desiredCount":1,"tags":{{tags}}}],"failures":[]}
                """))
            .When(["list-services"], Ok("""{"serviceArns":["arn:aws:ecs:us-east-1:1:service/test-cluster/myapp"]}"""));
    }

    /// <summary>Deploys myapp with <paramref name="config"/> and returns the spec hash apply tagged it with.</summary>
    private static async Task<string> DeployedSpecAsync(EnvironmentConfig config)
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], Ok("""{"clusters":[{"status":"ACTIVE"}]}"""))
            .When(["register-task-definition"], Ok("""{"taskDefinition":{"taskDefinitionArn":"arn:td/myapp:4"}}"""))
            .When(["list-services"], Ok("""{"serviceArns":["arn:aws:ecs:us-east-1:1:service/test-cluster/myapp"]}"""))
            .When(["update-service"], Ok("""{"service":{"serviceArn":"arn:aws:ecs:us-east-1:1:service/test-cluster/myapp"}}"""));
        var target = Target(fake);
        var manifest = EcsFixtures.SingleService("myapp");
        await target.PlanAsync(manifest, config, dir.Path, Ct);

        await target.ApplyServiceAsync(manifest, config, dir.Path, "myapp", Ct);

        var tag = fake.Calls.Single(c => c.Args.Contains("tag-resource") && c.Args.Any(a => a.StartsWith("key=deployify-spec,"))).Args.ToList();
        tag[tag.IndexOf("--resource-arn") + 1].ShouldBe("arn:aws:ecs:us-east-1:1:service/test-cluster/myapp");
        return tag.Single(a => a.StartsWith("key=deployify-spec,"))["key=deployify-spec,value=".Length..];
    }

    [Fact]
    public async Task AServiceDeployedFromTheSameFile_IsUnchanged_InDiffAndPlan()
    {
        var spec = await DeployedSpecAsync(Config());
        using var dir = new EcsFixtures.TempDir();
        var target = Target(Running(spec));

        var diff = await target.DiffAsync(EcsFixtures.SingleService("myapp"), Config(), dir.Path, Ct);
        var plan = await target.PlanAsync(EcsFixtures.SingleService("myapp"), Config(), dir.Path, Ct);

        diff.Single().Kind.ShouldBe(DiffKind.Unchanged);
        plan.Unchanged.ShouldBe(["myapp"]);
        plan.ToUpdate.ShouldBeEmpty();
    }

    [Fact]
    public async Task AChangedEnvironmentVariable_ShowsAsAChange()
    {
        var spec = await DeployedSpecAsync(Config("hello"));
        using var dir = new EcsFixtures.TempDir();
        var target = Target(Running(spec));

        var diff = await target.DiffAsync(EcsFixtures.SingleService("myapp"), Config("bonjour"), dir.Path, Ct);
        var plan = await target.PlanAsync(EcsFixtures.SingleService("myapp"), Config("bonjour"), dir.Path, Ct);

        var entry = diff.Single();
        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("taskDefinition");
        entry.OldValue.ShouldBe(spec);
        entry.NewValue.ShouldNotBe(spec);
        plan.ToUpdate.ShouldBe(["myapp"]);
    }

    [Fact]
    public async Task AServiceWithoutTheTag_ShowsAsChanged()
    {
        using var dir = new EcsFixtures.TempDir();

        var diff = await Target(Running(spec: null)).DiffAsync(EcsFixtures.SingleService("myapp"), Config(), dir.Path, Ct);

        diff.Single().Kind.ShouldBe(DiffKind.Changed);
        diff.Single().OldValue.ShouldBe("(not deployed from this version's task definition file)");
    }

    [Fact]
    public async Task AServiceEcsDoesNotHave_IsAdded()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-services"], Ok("""{"services":[],"failures":[{"reason":"MISSING"}]}"""))
            .When(["list-services"], Ok("""{"serviceArns":[]}"""));

        var plan = await Target(fake).PlanAsync(EcsFixtures.SingleService("myapp"), Config(), dir.Path, Ct);

        plan.ToCreate.ShouldBe(["myapp"]);
    }

    [Fact]
    public void TheSpecHash_IgnoresLineEndings()
        => EcsTaskDefinitionGenerator.SpecHash("{\r\n  \"a\": 1\r\n}").ShouldBe(EcsTaskDefinitionGenerator.SpecHash("{\n  \"a\": 1\n}"));

    [Fact]
    public async Task ARollback_TakesTheSpecTagOff()
    {
        var fake = Running("abc").When(["update-service"], Ok("""{"service":{"serviceArn":"arn:aws:ecs:us-east-1:1:service/test-cluster/myapp"}}"""));
        var snapshot = new ServiceSnapshot
        {
            ServiceName = "myapp", Existed = true, Revision = "arn:td/myapp:3", Data = new() { ["desiredCount"] = "1" }
        };

        await Target(fake).RestoreAsync(Config(), snapshot, Ct);

        var untag = fake.Single("untag-resource").Args.ToList();
        untag[untag.IndexOf("--resource-arn") + 1].ShouldBe("arn:aws:ecs:us-east-1:1:service/test-cluster/myapp");
        untag[untag.IndexOf("--tag-keys") + 1].ShouldBe("deployify-spec");
    }
}
