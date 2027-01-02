using System.Collections.Generic;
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

/// <summary>Service Connect: every port reachable at the address its placeholders resolve to, and clients without ports.</summary>
public sealed class EcsServiceConnectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0", Path = "Api/Api.csproj",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { ContainerPort = 8080, Protocol = "tcp", Scheme = "http", Transport = "http" },
                    ["grpc"] = new() { ContainerPort = 5001, Protocol = "tcp", Scheme = "http", Transport = "http2" },
                    ["stats"] = new() { ContainerPort = 8125, Protocol = "udp", Scheme = "udp" }
                }
            },
            ["worker"] = new()
            {
                Type = "project.v0", Path = "Worker/Worker.csproj",
                Env = new Dictionary<string, string> { ["services__api__grpc__0"] = "{api.bindings.grpc.url}" },
                References = [new AspireReference { Name = "api" }]
            }
        }
    };

    private static EnvironmentConfig Config()
    {
        var config = EcsFixtures.EcsConfigWithSubnets();
        var ecs = JsonSerializer.Deserialize<EcsTargetConfig>(((JsonElement)config.TargetConfig["ecs"]!).GetRawText())!;
        ecs.ServiceConnectNamespace = "shop.local";
        ecs.WaitForStable = false;
        config.TargetConfig["ecs"] = JsonSerializer.SerializeToElement(ecs);
        return config;
    }

    private static async Task<Dictionary<string, JsonElement>> DeployAsync()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = new FakeProcessRunner()
            .When(["describe-clusters"], Ok("""{"clusters":[{"status":"ACTIVE"}]}"""))
            .When(["register-task-definition"], Ok("""{"taskDefinition":{"taskDefinitionArn":"arn:td/x:1"}}"""))
            .When(["list-services"], Ok("""{"serviceArns":[]}"""))
            .When(["create-service"], Ok("""{"service":{"serviceArn":"arn:svc/x"}}"""));
        var target = new EcsDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };
        await target.PlanAsync(Manifest(), Config(), dir.Path, Ct);
        (await target.ApplyAsync(Manifest(), Config(), dir.Path, Ct)).ShouldAllBe(r => r.Success);

        return fake.Calls.Where(c => c.Args.Contains("create-service")).ToDictionary(
            c => c.Args[c.Args.ToList().IndexOf("--service-name") + 1],
            c => JsonDocument.Parse(c.Args[c.Args.ToList().IndexOf("--service-connect-configuration") + 1]).RootElement.Clone());
    }

    [Fact]
    public async Task EveryTcpPort_IsPublished_AtTheServicesNameAndThatPort()
    {
        var sc = (await DeployAsync())["api"];

        sc.GetProperty("namespace").GetString().ShouldBe("shop.local");
        var services = sc.GetProperty("services").EnumerateArray().ToList();
        services.Select(s => s.GetProperty("portName").GetString()).ShouldBe(["http", "grpc"]); // not the UDP port
        services.Select(s => s.GetProperty("discoveryName").GetString()).ShouldBe(["api", "api-grpc"]);
        services.Select(s => s.GetProperty("clientAliases")[0].GetProperty("dnsName").GetString()).ShouldBe(["api", "api"]);
        services.Select(s => s.GetProperty("clientAliases")[0].GetProperty("port").GetInt32()).ShouldBe([8080, 5001]);
    }

    [Fact]
    public async Task AServiceWithoutPorts_JoinsAsAClient()
    {
        var sc = (await DeployAsync())["worker"];

        sc.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        sc.GetProperty("namespace").GetString().ShouldBe("shop.local");
        sc.GetProperty("services").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task ThePlaceholderOfTheSecondPort_PointsAtAPublishedAlias()
    {
        var services = await DeployAsync();
        var generated = await new EcsTaskDefinitionGenerator().GenerateAsync(Manifest(), Config(), new EcsTargetConfig(), Ct);

        var url = generated.Single(s => s.Name == "worker").Env["services__api__grpc__0"];

        url.ShouldBe("http://api:5001");
        services["api"].GetProperty("services").EnumerateArray()
            .ShouldContain(s => s.GetProperty("clientAliases")[0].GetProperty("port").GetInt32() == 5001);
    }

    [Fact]
    public void NoTempFileIsLeft()
    {
        var client = new EcsCliClient(new EcsTargetConfig { ServiceConnectNamespace = "ns" }, NullLogger.Instance, new FakeProcessRunner());
        client.ServicePorts["api"] = [("http", 8080)];

        var args = client.ServiceConnectArgs("api");

        args[1].ShouldStartWith("{");
        Directory.GetFiles(Path.GetTempPath(), "deployify-sc-api-*").ShouldBeEmpty();
    }

    [Fact]
    public void AServiceNotBeingDeployed_KeepsItsConfiguration()
        => new EcsCliClient(new EcsTargetConfig { ServiceConnectNamespace = "ns" }, NullLogger.Instance, new FakeProcessRunner())
            .ServiceConnectArgs("api").ShouldBeEmpty();
}
