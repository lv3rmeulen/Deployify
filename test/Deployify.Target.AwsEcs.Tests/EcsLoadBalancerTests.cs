using System;
using System.Collections.Generic;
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

/// <summary>Services behind the user's own target groups (<c>ecs.targetGroups</c>, <c>ecs.targetGroupArn</c>).</summary>
public sealed class EcsLoadBalancerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EcsService Svc(string name, params EcsPortMapping[] ports)
    {
        var svc = new EcsService { Name = name };
        svc.PortMappings.AddRange(ports);
        return svc;
    }

    private static EcsPortMapping Http(int port, bool external = false, string name = "http")
        => new() { Name = name, ContainerPort = port, IsHttp = true, IsExternal = external };

    private static (IReadOnlyDictionary<string, EcsLoadBalancer> Result, List<string> Warnings) Resolve(EcsTargetConfig cfg, params EcsService[] services)
    {
        var warnings = new List<string>();
        return (EcsLoadBalancing.Resolve(services, cfg, warnings.Add), warnings);
    }

    [Fact]
    public void TargetGroups_PutEachServiceBehindItsOwn_OnItsExternalHttpPort()
    {
        var cfg = new EcsTargetConfig { TargetGroups = new() { ["web"] = "arn:tg/web", ["api"] = "arn:tg/api" } };

        var (result, warnings) = Resolve(cfg,
            Svc("web", new EcsPortMapping { Name = "tcp", ContainerPort = 9000 }, Http(8080, external: true)),
            Svc("api", Http(8081)));

        result["web"].Shorthand.ShouldBe("targetGroupArn=arn:tg/web,containerName=web,containerPort=8080");
        result["api"].ContainerPort.ShouldBe(8081);
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void ATargetGroupForAServiceWithoutHttp_StopsTheDeploy()
        => Should.Throw<InvalidOperationException>(() => Resolve(
                new EcsTargetConfig { TargetGroups = new() { ["redis"] = "arn:tg/r" } },
                Svc("redis", new EcsPortMapping { Name = "tcp", ContainerPort = 6379 })))
            .Message.ShouldContain("no HTTP endpoint");

    [Fact]
    public void TargetGroupArn_GoesToTheOneServiceWithAnExternalHttpEndpoint()
    {
        var (result, warnings) = Resolve(new EcsTargetConfig { TargetGroupArn = "arn:tg/1" },
            Svc("web", Http(8080, external: true)), Svc("api", Http(8081)));

        result.Keys.ShouldBe(["web"]);
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public void TargetGroupArn_WithSeveralExternalServices_IsLeftUnused_WithAWarning()
    {
        var (result, warnings) = Resolve(new EcsTargetConfig { TargetGroupArn = "arn:tg/1" },
            Svc("web", Http(8080, external: true)), Svc("admin", Http(8081, external: true)));

        result.ShouldBeEmpty();
        warnings.ShouldContain(w => w.Contains("web, admin have external HTTP endpoints"));
    }

    [Fact]
    public void AnExternalServiceWithoutATargetGroup_GetsAWarning()
        => Resolve(new EcsTargetConfig(), Svc("web", Http(8080, external: true))).Warnings
            .ShouldContain(w => w.StartsWith("web has an external HTTP endpoint, but no target group"));

    [Fact]
    public void CreateLoadBalancer_GetsAWarningThatItIsNotSupported()
        => Resolve(new EcsTargetConfig { CreateLoadBalancer = true }).Warnings
            .ShouldContain(w => w.StartsWith("ecs.createLoadBalancer isn't supported"));

    [Fact]
    public async Task CreateAndUpdate_PassTheLoadBalancer()
    {
        var manifest = new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["web"] = new()
                {
                    Type = "project.v0", Path = "Web/Web.csproj",
                    Bindings = new Dictionary<string, AspireBinding>
                    {
                        ["http"] = new() { ContainerPort = 8080, Scheme = "http", Protocol = "tcp", Transport = "http", IsExternal = true }
                    }
                }
            }
        };
        var config = EcsFixtures.EcsConfigWithSubnets();
        var ecs = JsonSerializer.Deserialize<EcsTargetConfig>(((JsonElement)config.TargetConfig["ecs"]!).GetRawText())!;
        ecs.TargetGroups = new() { ["web"] = "arn:aws:elasticloadbalancing:us-east-1:1:targetgroup/web/abc" };
        ecs.WaitForStable = false;
        config.TargetConfig["ecs"] = JsonSerializer.SerializeToElement(ecs);
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], new ProcessResult(0, """{"clusters":[{"status":"ACTIVE"}]}""", ""))
            .When(["register-task-definition"], new ProcessResult(0, """{"taskDefinition":{"taskDefinitionArn":"arn:td/web:1"}}""", ""))
            .When(["list-services"], new ProcessResult(0, """{"serviceArns":[]}""", ""))
            .When(["create-service"], new ProcessResult(0, """{"service":{"serviceArn":"arn:svc/web"}}""", ""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };
        await target.PlanAsync(manifest, config, dir.Path, Ct);

        (await target.ApplyAsync(manifest, config, dir.Path, Ct)).Single().Success.ShouldBeTrue();

        var args = fake.Single("create-service").Args.ToList();
        args[args.IndexOf("--load-balancers") + 1]
            .ShouldBe("targetGroupArn=arn:aws:elasticloadbalancing:us-east-1:1:targetgroup/web/abc,containerName=web,containerPort=8080");
    }
}
