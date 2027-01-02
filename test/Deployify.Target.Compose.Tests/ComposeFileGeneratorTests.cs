using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

public sealed class ComposeFileGeneratorTests
{
    private readonly ComposeFileGenerator _sut = new();

    private static ComposeTargetConfig Cfg(
        string project = "testproject", bool profiles = false,
        bool envFile = false, bool merged = true) => new()
    {
        ProjectName = project, RestartPolicy = "unless-stopped",
        GenerateProfiles = profiles, GenerateEnvFile = envFile,
        GenerateMergedFile = merged, GenerateHealthChecks = true
    };

    // Generate (model) ---------------------------------------------------

    [Fact]
    public async Task Generate_SkipsParametersAndValues()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.ManifestWithIgnoredTypes(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.ShouldHaveSingleItem().Name.ShouldBe("api");
    }

    [Fact]
    public async Task Generate_SetsImage_FromRegistry_ForProjects()
    {
        var config = Fixtures.ComposeConfig();
        config.ContainerRegistry = "registry.example.com/app";
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, Cfg(), TestContext.Current.CancellationToken);
        svcs[0].Image.ShouldBe("registry.example.com/app/api");
    }

    [Fact]
    public async Task Generate_SetsImage_Directly_ForContainers()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("redis", "container.v0"), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs[0].Image.ShouldBe("docker.io/library/nginx:latest");
    }

    [Fact]
    public async Task Generate_SetsImageTag_FromConfig()
    {
        var config = Fixtures.ComposeConfig();
        config.ImageTag = "sha-abc";
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService(), config, Cfg(), TestContext.Current.CancellationToken);
        svcs[0].ImageTag.ShouldBe("sha-abc");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_ImageTag()
    {
        var config = Fixtures.ComposeConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { ImageTag = "canary" };
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, Cfg(), TestContext.Current.CancellationToken);
        svcs[0].ImageTag.ShouldBe("canary");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_Count()
    {
        var config = Fixtures.ComposeConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 3 };
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, Cfg(), TestContext.Current.CancellationToken);
        svcs[0].Replicas.ShouldBe(3);
    }

    [Fact]
    public async Task Generate_MergesEnvVars()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.Single(s => s.Name == "api").Env.ShouldContainKey("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task Generate_PopulatesDependsOn_FromReferences()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.Single(s => s.Name == "worker").DependsOn.ShouldContain("api");
        // single item implied;
    }

    [Fact]
    public async Task Generate_PopulatesPorts()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.Single(s => s.Name == "api").Ports.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Generate_AllocatesUniqueHostPorts()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        var all = svcs.SelectMany(s => s.Ports).Select(p => p.HostPort).ToList();
        all.ShouldBeUnique();
    }

    [Fact]
    public async Task Generate_SetsProfiles_WhenEnabled()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(profiles: true), TestContext.Current.CancellationToken);
        svcs.Single(s => s.Name == "api").Profiles.ShouldContain("prod");
        svcs.Single(s => s.Name == "redis").Profiles.ShouldContain("dev");
    }

    [Fact]
    public async Task Generate_NoProfiles_WhenDisabled()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(profiles: false), TestContext.Current.CancellationToken);
        svcs.All(s => s.Profiles.Count == 0).ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_SetsRestartPolicy()
    {
        var cfg = Cfg();
        cfg.RestartPolicy = "on-failure";
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        svcs[0].RestartPolicy.ShouldBe("on-failure");
    }

    [Fact]
    public async Task Generate_MarksProjectServices()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.Single(s => s.Name == "api").IsProjectService.ShouldBeTrue();
        svcs.Single(s => s.Name == "redis").IsProjectService.ShouldBeFalse();
    }

    [Fact]
    public async Task Generate_EmptyManifest_ReturnsNoServices()
    {
        var svcs = await _sut.GenerateAsync(Fixtures.EmptyManifest(), Fixtures.ComposeConfig(), Cfg(), TestContext.Current.CancellationToken);
        svcs.ShouldBeEmpty();
    }

    // WriteServiceFileAsync ----------------------------------------------

    [Fact]
    public async Task WriteServiceFile_CreatesComposeYml()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        File.Exists(path).ShouldBeTrue();
        path.ShouldEndWith("compose.yml");
    }

    [Fact]
    public async Task WriteServiceFile_ContainsServiceName()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("myservice"), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("myservice:");
    }

    [Fact]
    public async Task WriteServiceFile_ContainsImage()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var config = Fixtures.ComposeConfig();
        config.ContainerRegistry = "reg.example.com/app";
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("reg.example.com/app/api");
    }

    /// <summary>An api with an external HTTP endpoint on 8080 and a database on 5432 that isn't.</summary>
    private static AspireManifest ApiAndDatabase() => new()
    {
        Resources = new System.Collections.Generic.Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0", Path = "Api/Api.csproj",
                Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", TargetPort = 8080, IsExternal = true } }
            },
            ["pg"] = new()
            {
                Type = "container.v0", Image = "docker.io/library/postgres:17",
                Bindings = new() { ["tcp"] = new() { Scheme = "tcp", Protocol = "tcp", TargetPort = 5432 } }
            }
        }
    };

    private async Task<string> MergedFileAsync(ComposeTargetConfig cfg)
    {
        using var dir = new TempDir();
        var svcs = await _sut.GenerateAsync(ApiAndDatabase(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken);
        return await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ExternalEndpoints_ArePublished_OnEveryAddress()
        => (await MergedFileAsync(Cfg())).ShouldContain("\"8080:8080/tcp\"");

    /// <summary>A database is reached over the project network; published, Docker would open it past the host's firewall.</summary>
    [Fact]
    public async Task InternalEndpoints_AreNotPublished()
    {
        var yaml = await MergedFileAsync(Cfg());

        yaml.ShouldNotContain("5432:");
        yaml.ShouldNotContain("127.0.0.1");
    }

    [Fact]
    public async Task InternalEndpoints_ArePublishedOnLoopback_WhenAsked()
    {
        var cfg = Cfg();
        cfg.PublishInternalPorts = true;

        var yaml = await MergedFileAsync(cfg);

        yaml.ShouldContain("\"127.0.0.1:5432:5432/tcp\"");
        yaml.ShouldContain("\"8080:8080/tcp\"");
    }

    /// <summary>Resources named by the key, each with one binding.</summary>
    private static AspireManifest Containers(params (string Name, AspireBinding Binding)[] resources) => new()
    {
        Resources = resources.ToDictionary(
            r => r.Name,
            r => new AspireResource
            {
                Type = "container.v0", Image = "docker.io/library/postgres:17",
                Bindings = new() { ["tcp"] = r.Binding }
            })
    };

    private static AspireBinding Tcp(int targetPort, int? port = null, bool external = false, string protocol = "tcp")
        => new() { Scheme = "tcp", Protocol = protocol, TargetPort = targetPort, Port = port, IsExternal = external };

    private async Task<Dictionary<string, string>> PublishedAsync(AspireManifest manifest, ComposeTargetConfig cfg)
    {
        var svcs = await _sut.GenerateAsync(manifest, Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        return svcs.ToDictionary(s => s.Name, s => string.Join(",", s.Ports.Select(p => ComposeFileGenerator.PortMapping(p, cfg) ?? "-")));
    }

    /// <summary>Two databases on 5432 inside their containers can't both have the host's 5432.</summary>
    [Fact]
    public async Task TwoPublishedPorts_OnTheSameContainerPort_GetDifferentHostPorts()
    {
        var cfg = Cfg();
        cfg.PublishInternalPorts = true;

        var published = await PublishedAsync(Containers(("pg", Tcp(5432)), ("pg2", Tcp(5432))), cfg);

        published["pg"].ShouldBe("127.0.0.1:5432:5432/tcp");
        published["pg2"].ShouldBe("127.0.0.1:5433:5432/tcp");
    }

    [Fact]
    public async Task AHostPortFromTheAppHost_IsKept_AndOthersMoveAroundIt()
    {
        var published = await PublishedAsync(
            Containers(("web", Tcp(8080, external: true)), ("api", Tcp(5000, port: 8080, external: true))), Cfg());

        published["api"].ShouldBe("8080:5000/tcp");
        published["web"].ShouldBe("8081:8080/tcp");
    }

    [Fact]
    public async Task TwoResources_AskingForTheSameHostPort_StopTheRun()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => PublishedAsync(
            Containers(("a", Tcp(80, port: 8080, external: true)), ("b", Tcp(81, port: 8080, external: true))), Cfg()));

        ex.Message.ShouldContain("a and b both publish host port 8080/tcp");
    }

    [Fact]
    public async Task TcpAndUdp_OnOneNumber_DontCollide()
    {
        var published = await PublishedAsync(
            Containers(("dns", Tcp(53, external: true)), ("dns-udp", Tcp(53, external: true, protocol: "udp"))), Cfg());

        published["dns"].ShouldBe("53:53/tcp");
        published["dns-udp"].ShouldBe("53:53/udp");
    }

    /// <summary>An internal port that isn't published takes no host port away from a published one.</summary>
    [Fact]
    public async Task UnpublishedPorts_DontTakeHostPorts()
    {
        var published = await PublishedAsync(Containers(("pg", Tcp(5432)), ("pg-public", Tcp(5432, external: true))), Cfg());

        published["pg"].ShouldBe("-");
        published["pg-public"].ShouldBe("5432:5432/tcp");
    }

    private async Task<string> MergedWithCountAsync(AspireManifest manifest, string service, int count, ComposeTargetConfig cfg)
    {
        var config = Fixtures.ComposeConfig();
        config.ServiceOverrides[service] = new ServiceOverride { Count = count };
        using var dir = new TempDir();
        var svcs = await _sut.GenerateAsync(manifest, config, cfg, TestContext.Current.CancellationToken);
        return await File.ReadAllTextAsync(await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
    }

    /// <summary>Before, the count was read and shown by explain, but Compose always ran one container (#14).</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(0)]
    public async Task TheCount_IsWrittenAsReplicas(int count)
        => (await MergedWithCountAsync(Containers(("worker", Tcp(9000))), "worker", count, Cfg()))
            .ShouldContain($"deploy:\n      replicas: {count}");

    [Fact]
    public async Task ACountOfOne_WritesNoDeploySection()
        => (await MergedWithCountAsync(Containers(("worker", Tcp(9000))), "worker", 1, Cfg())).ShouldNotContain("deploy:");

    [Fact]
    public async Task ACountAboveOne_WithAPublishedPort_IsRefused()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            MergedWithCountAsync(Containers(("web", Tcp(8080, external: true))), "web", 2, Cfg()));

        ex.Message.ShouldContain("web has a count of 2, but publishes 8080/tcp on the Docker host");
    }

    [Fact]
    public async Task ACountAboveOne_WithADaprSidecar_IsRefused()
    {
        var manifest = Containers(("worker", Tcp(9000)));
        manifest.Resources["worker"].Annotations = new() { ["dapr/enabled"] = "true" };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => MergedWithCountAsync(manifest, "worker", 2, Cfg()));

        ex.Message.ShouldContain("Dapr sidecar");
    }

    /// <summary>With the dev profile, a container with a Dapr sidecar started without it (#13).</summary>
    [Fact]
    public async Task ADaprSidecar_IsInItsAppsProfiles()
    {
        var manifest = Containers(("cache", Tcp(6379)));
        manifest.Resources["cache"].Annotations = new() { ["dapr/enabled"] = "true" };
        using var dir = new TempDir();
        var cfg = Cfg(profiles: true);
        var svcs = await _sut.GenerateAsync(manifest, Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var yaml = await File.ReadAllTextAsync(await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

        yaml.Split("cache-dapr:")[1].ShouldContain("profiles:\n      - dev\n      - prod");
    }

    [Fact]
    public async Task Explain_SaysWhichPortsArePublished()
    {
        var target = new ComposeDeploymentTarget(
            NSubstitute.Substitute.For<Deployify.Core.Interfaces.IPublisher>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ComposeDeploymentTarget>.Instance);

        var explained = await target.ExplainAsync(ApiAndDatabase(), Fixtures.ComposeConfig(), TestContext.Current.CancellationToken);

        explained.Single(e => e.Name == "api").Ports.ShouldBe(["8080→8080/tcp"]);
        explained.Single(e => e.Name == "pg").Ports.ShouldBe(["5432/tcp (internal, not published)"]);
    }

    [Fact]
    public async Task WriteServiceFile_NoHealthCheck_ByDefault()
    {
        // Aspire images ship without curl/wget, so a generated healthcheck would mark
        // every service unhealthy. Healthchecks are opt-in.
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api", "project.v0", 8080), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldNotContain("healthcheck:");
    }

    /// <summary>
    /// A per-service file can't name services it doesn't define: docker compose config refuses it, so validate
    /// failed for every service with a dependency (#15). The merged file, which apply uses, keeps them.
    /// </summary>
    [Fact]
    public async Task Dependencies_AreInTheMergedFile_NotInPerServiceFiles()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var worker = svcs.Single(s => s.Name == "worker");
        var path = await _sut.WriteServiceFileAsync(worker, dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldNotContain("depends_on:");
        var merged = await File.ReadAllTextAsync(await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        merged.Split("\n  worker:")[1].ShouldContain("depends_on:\n      api:");
    }

    [Fact]
    public async Task WriteServiceFile_WritesEnvFile_WhenEnabled()
    {
        using var dir = new TempDir();
        var cfg = Cfg(envFile: true);
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(envFile: true), cfg, TestContext.Current.CancellationToken);
        var api = svcs.Single(s => s.Name == "api");
        await _sut.WriteServiceFileAsync(api, dir.Path, cfg, TestContext.Current.CancellationToken);
        File.Exists(Path.Combine(dir.Path, "api", ".env")).ShouldBeTrue();
    }

    [Fact]
    public async Task WriteServiceFile_NoEnvFile_WhenDisabled()
    {
        using var dir = new TempDir();
        var cfg = Cfg(envFile: false);
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(envFile: false), cfg, TestContext.Current.CancellationToken);
        var api = svcs.Single(s => s.Name == "api");
        await _sut.WriteServiceFileAsync(api, dir.Path, cfg, TestContext.Current.CancellationToken);
        File.Exists(Path.Combine(dir.Path, "api", ".env")).ShouldBeFalse();
    }

    [Fact]
    public async Task WriteServiceFile_CreatesSubdirectory()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        Directory.Exists(Path.Combine(dir.Path, "myapp")).ShouldBeTrue();
    }

    // WriteMergedFileAsync -----------------------------------------------

    [Fact]
    public async Task WriteMergedFile_CreatesComposeYmlAtRoot()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken);
        path.ShouldBe(Path.Combine(dir.Path, "compose.yml"));
        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public async Task WriteMergedFile_ContainsAllServiceNames()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken);
        var yaml = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        yaml.ShouldContain("api:");
        yaml.ShouldContain("worker:");
        yaml.ShouldContain("redis:");
    }

    [Fact]
    public async Task WriteMergedFile_ContainsProjectNetworkName()
    {
        using var dir = new TempDir();
        var cfg = Cfg("mynet");
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig("mynet"), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("mynet:");
    }

    /// <summary>
    /// Jobs run from their own file: it must name the very network the services are on. Compose
    /// would call a network it created itself "{project}_{network}", so both declare it external.
    /// </summary>
    [Fact]
    public async Task MergedFile_AndServiceFiles_JoinTheSameExternalNetwork()
    {
        using var dir = new TempDir();
        var cfg = Cfg("myproj");
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig("myproj"), cfg, TestContext.Current.CancellationToken);
        var merged = await File.ReadAllTextAsync(
            await _sut.WriteMergedFileAsync(svcs, dir.Path, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        var single = await File.ReadAllTextAsync(
            await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);

        const string network = "networks:\n  myproj:\n    external: true\n";
        merged.ShouldEndWith(network);
        single.ShouldEndWith(network);
        merged.ShouldNotContain("driver: bridge");
    }

    [Fact]
    public async Task WriteAllServiceFiles_CreatesSubdirPerService()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        var svcs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        foreach (var svc in svcs)
        {
            await _sut.WriteServiceFileAsync(svc, dir.Path, cfg, TestContext.Current.CancellationToken);
        }

        Directory.GetDirectories(dir.Path).Length.ShouldBe(3);
    }

    [Fact]
    public async Task WriteServiceFile_ContainsRestartPolicy()
    {
        using var dir = new TempDir();
        var cfg = Cfg();
        cfg.RestartPolicy = "always";
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("restart: always");
    }

    [Fact]
    public async Task WriteServiceFile_ContainsNetwork()
    {
        using var dir = new TempDir();
        var cfg = Cfg("myproj");
        var svcs = await _sut.GenerateAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig("myproj"), cfg, TestContext.Current.CancellationToken);
        var path = await _sut.WriteServiceFileAsync(svcs[0], dir.Path, cfg, TestContext.Current.CancellationToken);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("myproj");
    }

    [Fact]
    public async Task Generate_PutsDockerfileBuilds_InTheProdProfileOnly()
    {
        var manifest = new AspireManifest
        {
            Resources = new System.Collections.Generic.Dictionary<string, AspireResource>
            {
                ["frontend"] = new() { Type = "dockerfile.v0", Path = "/src/frontend/Dockerfile", Context = "/src/frontend" }
            }
        };

        var svcs = await _sut.GenerateAsync(manifest, Fixtures.ComposeConfig(), Cfg(profiles: true), TestContext.Current.CancellationToken);

        svcs.ShouldHaveSingleItem().Profiles.ShouldBe(["prod"]);
    }
}
