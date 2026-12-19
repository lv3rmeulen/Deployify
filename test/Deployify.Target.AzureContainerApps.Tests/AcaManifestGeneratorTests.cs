using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

public sealed class AcaManifestGeneratorTests
{
    private readonly AcaManifestGenerator _sut = new();

    // ── Generate (model) ─────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SkipsParametersAndValues()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.ManifestWithIgnoredTypes(), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps.ShouldHaveSingleItem().Name.ShouldBe("api");
    }

    [Fact]
    public async Task Generate_SetsImage_FromRegistry_ForProjects()
    {
        var config = AcaFixtures.AcaConfig();
        config.ContainerRegistry = "myregistry.azurecr.io/myapp";
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].Image.ShouldBe("myregistry.azurecr.io/myapp/api");
    }

    [Fact]
    public async Task Generate_SetsImage_Directly_ForContainers()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("redis", "container.v0"), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].Image.ShouldBe("docker.io/library/nginx:latest");
    }

    [Fact]
    public async Task Generate_SetsImageTag_FromConfig()
    {
        var config = AcaFixtures.AcaConfig();
        config.ImageTag = "sha-abc123";
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService(), config, new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].ImageTag.ShouldBe("sha-abc123");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_ImageTag()
    {
        var config = AcaFixtures.AcaConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { ImageTag = "canary" };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("myapp"), config, new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].ImageTag.ShouldBe("canary");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_Count_AffectsMaxReplicas()
    {
        var config = AcaFixtures.AcaConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 5 };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("myapp"), config, new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].MaxReplicas.ShouldBe(5);
    }

    [Fact]
    public async Task Generate_MergesEnvVars()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SimpleManifest(), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps.Single(a => a.Name == "api").Env.ShouldContainKey("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task Generate_PopulatesPorts()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SimpleManifest(), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps.Single(a => a.Name == "api").Ports.ShouldContain(p => p.ContainerPort == 8080);
    }

    [Fact]
    public async Task Generate_PopulatesDependencies()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SimpleManifest(), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps.Single(a => a.Name == "worker").Dependencies.ShouldContain("api");
        // single item implied;
    }

    [Fact]
    public async Task Generate_SetsMinAndMaxReplicas_FromConfig()
    {
        var acaCfg = new AcaTargetConfig { MinReplicas = 1, MaxReplicas = 10 };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService(), AcaFixtures.AcaConfig(), acaCfg, TestContext.Current.CancellationToken);
        apps[0].MinReplicas.ShouldBe(1);
        apps[0].MaxReplicas.ShouldBe(10);
    }

    [Fact]
    public async Task Generate_SetsIsProjectService_ForProjects()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api", "project.v0"), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].IsProjectService.ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_SetsIsProjectService_False_ForContainers()
    {
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("redis", "container.v0"), AcaFixtures.AcaConfig(), new AcaTargetConfig(), TestContext.Current.CancellationToken);
        apps[0].IsProjectService.ShouldBeFalse();
    }

    [Fact]
    public async Task Generate_PropagatesIngressType()
    {
        var acaCfg = new AcaTargetConfig { IngressType = AcaIngressType.Internal };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService(), AcaFixtures.AcaConfig(), acaCfg, TestContext.Current.CancellationToken);
        apps[0].IngressType.ShouldBe(AcaIngressType.Internal);
    }

    // ── WriteAppSpecAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task WriteAppSpec_CreatesFile_WithServiceName()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig { Location = "eastus" };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("myapi"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);

        File.Exists(path).ShouldBeTrue();
        path.ShouldEndWith("myapi.containerapp.json");
    }

    [Fact]
    public async Task WriteAppSpec_ProducesValidJson()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig();
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var act = () => JsonDocument.Parse(json);

        Should.NotThrow(act);
    }

    [Fact]
    public async Task WriteAppSpec_ContainsAppName()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig();
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("myapi"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        doc.RootElement.GetProperty("name").GetString().ShouldBe("myapi");
    }

    [Fact]
    public async Task WriteAppSpec_ContainsLocation()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig(location: "westeurope");
        var acaCfg = new AcaTargetConfig { Location = "westeurope" };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("westeurope");
    }

    [Fact]
    public async Task WriteAppSpec_ContainsImageWithTag()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.ImageTag = "v3";
        var acaCfg = new AcaTargetConfig();
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("reg.io/myapp/api:v3");
    }

    [Fact]
    public async Task WriteAppSpec_ContainsIngress_WhenHttpBindingPresent()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig { IngressType = AcaIngressType.External };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api", "project.v0", 8080), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("ingress");
        json.ShouldContain("8080");
    }

    [Fact]
    public async Task WriteAppSpec_IngressExternal_True_WhenExternalIngress()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig { IngressType = AcaIngressType.External };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api", "project.v0", 8080, external: true), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        var ingress = doc.RootElement
            .GetProperty("properties")
            .GetProperty("configuration")
            .GetProperty("ingress");
        ingress.GetProperty("external").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task WriteAppSpec_ContainsScaleMinMax()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig { MinReplicas = 1, MaxReplicas = 5 };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        var scale = doc.RootElement
            .GetProperty("properties")
            .GetProperty("template")
            .GetProperty("scale");
        scale.GetProperty("minReplicas").GetInt32().ShouldBe(1);
        scale.GetProperty("maxReplicas").GetInt32().ShouldBe(5);
    }

    [Fact]
    public async Task WriteAppSpec_ContainsAcrRegistry_WhenConfigured()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfigWithAcr("myregistry.azurecr.io");
        var acaCfg = new AcaTargetConfig { AcrLoginServer = "myregistry.azurecr.io" };
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("myregistry.azurecr.io");
    }

    [Fact]
    public async Task WriteAppSpec_ContainsEnvVars_WhenPresent()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig();
        var apps = await _sut.GenerateAsync(AcaFixtures.SimpleManifest(), config, acaCfg, TestContext.Current.CancellationToken);
        var api = apps.Single(a => a.Name == "api");

        var path = await _sut.WriteAppSpecAsync(api, config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);

        json.ShouldContain("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task WriteAppSpec_GeneratesAllServices()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig();
        foreach (var app in await _sut.GenerateAsync(AcaFixtures.SimpleManifest(), config, acaCfg, TestContext.Current.CancellationToken))
        {
            await _sut.WriteAppSpecAsync(app, config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        }

        Directory.GetFiles(dir.Path, "*.containerapp.json").Length.ShouldBe(3);
    }

    [Fact]
    public async Task WriteAppSpec_IsIdempotent()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var acaCfg = new AcaTargetConfig();
        var apps = await _sut.GenerateAsync(AcaFixtures.SingleService("api"), config, acaCfg, TestContext.Current.CancellationToken);

        var path1 = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);
        var path2 = await _sut.WriteAppSpecAsync(apps[0], config, acaCfg, dir.Path, TestContext.Current.CancellationToken);

        path1.ShouldBe(path2);
        Directory.GetFiles(dir.Path, "*.containerapp.json").Length.ShouldBe(1);
    }
}
