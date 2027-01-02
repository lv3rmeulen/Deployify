using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

public sealed class EcsTaskDefinitionGeneratorTests
{
    private readonly EcsTaskDefinitionGenerator _sut = new();

    // ── Generate (model) ─────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SkipsParametersAndValues()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.ManifestWithIgnoredTypes(), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services.ShouldHaveSingleItem().Name.ShouldBe("api");
    }

    [Fact]
    public async Task Generate_SetsImage_FromRegistry_ForProjects()
    {
        var config = EcsFixtures.EcsConfig();
        config.ContainerRegistry = "123456789.dkr.ecr.us-east-1.amazonaws.com/myapp";
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].Image.ShouldBe("123456789.dkr.ecr.us-east-1.amazonaws.com/myapp/api");
    }

    [Fact]
    public async Task Generate_SetsImage_Directly_ForContainers()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("redis", "container.v0"), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].Image.ShouldBe("docker.io/library/nginx:latest");
    }

    [Fact]
    public async Task Generate_SetsImageTag_FromConfig()
    {
        var config = EcsFixtures.EcsConfig();
        config.ImageTag = "sha-abc123";
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService(), config, new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].ImageTag.ShouldBe("sha-abc123");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_ImageTag()
    {
        var config = EcsFixtures.EcsConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { ImageTag = "canary" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("myapp"), config, new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].ImageTag.ShouldBe("canary");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_Count()
    {
        var config = EcsFixtures.EcsConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 5 };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("myapp"), config, new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].DesiredCount.ShouldBe(5);
    }

    [Fact]
    public async Task Generate_MergesEnvVars()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SimpleManifest(), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services.Single(s => s.Name == "api").Env.ShouldContainKey("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task Generate_PopulatesPortMappings()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SimpleManifest(), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services.Single(s => s.Name == "api").PortMappings.ShouldHaveSingleItem()
            .ContainerPort.ShouldBe(8080);
    }

    [Fact]
    public async Task Generate_PopulatesDependencies()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SimpleManifest(), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services.Single(s => s.Name == "worker").Dependencies.ShouldContain("api");
        // single item implied;
    }

    [Fact]
    public async Task Generate_SetsDefaultCpuAndMemory()
    {
        var cfg = new EcsTargetConfig { DefaultCpu = 512, DefaultMemory = 1024 };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService(), EcsFixtures.EcsConfig(), cfg, TestContext.Current.CancellationToken);
        services[0].Cpu.ShouldBe(512);
        services[0].Memory.ShouldBe(1024);
    }

    [Fact]
    public async Task Generate_SetsIsProjectService_ForProjects()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api", "project.v0"), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].IsProjectService.ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_SetsIsProjectService_False_ForContainers()
    {
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("redis", "container.v0"), EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken);
        services[0].IsProjectService.ShouldBeFalse();
    }

    // ── WriteTaskDefinitionAsync ──────────────────────────────────────────────

    [Fact]
    public async Task WriteTaskDefinition_CreatesFile_WithServiceName()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { Region = "us-east-1", ClusterName = "test" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("myapi"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);

        File.Exists(path).ShouldBeTrue();
        path.ShouldEndWith("myapi.taskdef.json");
    }

    [Fact]
    public async Task WriteTaskDefinition_ProducesValidJson()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { Region = "eu-west-1" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        var act = () => JsonDocument.Parse(json);
        Should.NotThrow(act);
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsFamily()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { ClusterName = "main", DeployifyEnvironment = "prod" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("myapi"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        doc.RootElement.GetProperty("family").GetString().ShouldBe("main-prod-myapi");
        doc.RootElement.GetProperty("tags").EnumerateArray()
            .Select(t => (t.GetProperty("key").GetString(), t.GetProperty("value").GetString()))
            .ShouldBe([("deployify-managed-by", "deployify"), ("deployify-env", "prod")]);
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsContainerDefinition()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        doc.RootElement.GetProperty("containerDefinitions").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsImageWithTag()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.ImageTag = "v2";
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("reg.io/myapp/api:v2");
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsPortMappings_WhenBindingsPresent()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api", "project.v0", 8080), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        var container = doc.RootElement.GetProperty("containerDefinitions")[0];
        container.GetProperty("portMappings").GetArrayLength().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsEnvVars_WhenPresent()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SimpleManifest(), config, ecsCfg, TestContext.Current.CancellationToken);
        var api = services.Single(s => s.Name == "api");

        var path = await _sut.WriteTaskDefinitionAsync(api, config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsLogConfiguration()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { Region = "ap-southeast-1" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("awslogs");
        json.ShouldContain("ap-southeast-1");
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsFargate_RequiresCompatibility()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { LaunchType = EcsLaunchType.Fargate };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("FARGATE");
    }

    [Fact]
    public async Task WriteTaskDefinition_ContainsNetworkMode_Awsvpc()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("awsvpc");
    }

    [Fact]
    public async Task WriteTaskDefinition_IncludesExecutionRole_WhenConfigured()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig { ExecutionRoleArn = "arn:aws:iam::123:role/ecsExec" };
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("arn:aws:iam::123:role/ecsExec");
    }

    [Fact]
    public async Task WriteTaskDefinition_GeneratesAllServices()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        foreach (var svc in await _sut.GenerateAsync(EcsFixtures.SimpleManifest(), config, ecsCfg, TestContext.Current.CancellationToken))
        {
            await _sut.WriteTaskDefinitionAsync(svc, config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        }

        Directory.GetFiles(dir.Path, "*.taskdef.json").Length.ShouldBe(3);
    }

    [Fact]
    public async Task WriteTaskDefinition_IsIdempotent()
    {
        using var dir = new EcsFixtures.TempDir();
        var config = EcsFixtures.EcsConfig();
        var ecsCfg = new EcsTargetConfig();
        var services = await _sut.GenerateAsync(EcsFixtures.SingleService("api"), config, ecsCfg, TestContext.Current.CancellationToken);

        var path1 = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);
        var path2 = await _sut.WriteTaskDefinitionAsync(services[0], config, ecsCfg, dir.Path, TestContext.Current.CancellationToken);

        path1.ShouldBe(path2);
        Directory.GetFiles(dir.Path, "*.taskdef.json").Length.ShouldBe(1);
    }

    [Fact]
    public async Task AGrpcApp_IsCalledOverGrpc_OnItsGrpcEndpoint()
    {
        using var dir = new EcsFixtures.TempDir();
        var generator = new EcsTaskDefinitionGenerator();
        var manifest = EcsFixtures.SingleService("api");
        manifest.Resources["api"].Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080 }, ["grpc"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http2", TargetPort = 5000 } };
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true", ["dapr/app-protocol"] = "grpc" };
        var service = (await generator.GenerateAsync(manifest, EcsFixtures.EcsConfig(), new EcsTargetConfig(), TestContext.Current.CancellationToken))[0];

        var path = await generator.WriteTaskDefinitionAsync(
            service, EcsFixtures.EcsConfig(), new EcsTargetConfig(), dir.Path, TestContext.Current.CancellationToken);

        System.Text.RegularExpressions.Regex.IsMatch(
            System.IO.File.ReadAllText(path), @"--app-port\W+5000\W+--app-protocol\W+grpc").ShouldBeTrue();
    }
}
