using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

public sealed class ConsulJobGeneratorModelTests
{
    private readonly ConsulJobGenerator _sut = new(NullLogger<ConsulJobGenerator>.Instance);

    // ── Filtering ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SkipsParameterAndValueTypes()
    {
        var jobs = await _sut.GenerateAsync(
            Fixtures.ManifestWithIgnoredTypes(),
            Fixtures.EnvConfig(),
            Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);

        jobs.ShouldHaveSingleItem().Name.ShouldBe("api");
    }

    // ── Image resolution ──────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SetsImage_FromRegistry_ForProjects()
    {
        var config = Fixtures.EnvConfig(registry: "reg.io/myapp");
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Image.ShouldBe("reg.io/myapp/api");
    }

    [Fact]
    public async Task Generate_SetsImage_Directly_ForContainers()
    {
        var jobs = await _sut.GenerateAsync(
            Fixtures.SingleService("redis", "container.v0"),
            Fixtures.EnvConfig(),
            Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Image.ShouldBe("docker.io/library/nginx:latest");
    }

    [Fact]
    public async Task Generate_UsesServiceName_WhenNoRegistry()
    {
        var config = Fixtures.EnvConfig(registry: "");
        config.ContainerRegistry = null;
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Image.ShouldBe("api");
    }

    // ── ImageTag ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SetsImageTag_FromConfig()
    {
        var config = Fixtures.EnvConfig(tag: "sha-abc123");
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].ImageTag.ShouldBe("sha-abc123");
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_ImageTag()
    {
        var config = Fixtures.EnvConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { ImageTag = "canary" };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].ImageTag.ShouldBe("canary");
    }

    // ── Count ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_DefaultCount_IsOne()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Count.ShouldBe(1);
    }

    [Fact]
    public async Task Generate_RespectsServiceOverride_Count()
    {
        var config = Fixtures.EnvConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 4 };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Count.ShouldBe(4);
    }

    // ── Env vars ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_MergesEnvVars_FromManifest()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs.Single(j => j.Name == "api").Env.ShouldContainKey("ASPNETCORE_ENVIRONMENT");
    }

    [Fact]
    public async Task Generate_MergesEnvVars_FromServiceOverride()
    {
        var config = Fixtures.EnvConfig();
        config.ServiceOverrides["api"] = new ServiceOverride { Env = { ["MY_VAR"] = "hello" } };
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), config, Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs.Single(j => j.Name == "api").Env.ShouldContainKey("MY_VAR");
    }

    // ── Ports ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_PopulatsPorts_FromBindings()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs.Single(j => j.Name == "api").Ports.ShouldContain(p => p.ContainerPort == 8080);
    }

    [Fact]
    public async Task Generate_SetsPortProtocol()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs.Single(j => j.Name == "api").Ports[0].Protocol.ShouldBe("http");
    }

    // ── Dependencies & upstreams ───────────────────────────────────────────────

    [Fact]
    public async Task Generate_PopulatesDependencies_FromReferences()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs.Single(j => j.Name == "worker").Dependencies.ShouldContain("api");
        // single item implied;
    }

    [Fact]
    public async Task Generate_ResolvesUpstreams_ForEachDependency()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        var worker = jobs.Single(j => j.Name == "worker");
        worker.Upstreams.ShouldContain(u => u.DestinationName == "api");
    }

    [Fact]
    public async Task Generate_AssignsUpstreamBasePort_ToFirstDependency()
    {
        var cfg = Fixtures.DefaultConsulCfg(upstreamBase: 15000);
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        var worker = jobs.Single(j => j.Name == "worker");
        worker.Upstreams[0].LocalBindPort.ShouldBe(15000);
    }

    [Fact]
    public async Task Generate_AssignsIncrementingPorts_ForMultipleDependencies()
    {
        var cfg = Fixtures.DefaultConsulCfg(upstreamBase: 15000);
        var jobs = await _sut.GenerateAsync(Fixtures.ManifestWithDependencyChain(), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        var api = jobs.Single(j => j.Name == "api");
        var ports = api.Upstreams.Select(u => u.LocalBindPort).ToList();
        ports.ShouldBe([15000, 15001], ignoreOrder: true);
        ports.ShouldBeUnique();
    }

    [Fact]
    public async Task Generate_UpstreamPorts_SkipThePortsOfTheGroupItself()
    {
        // The upstreams share the group's network namespace with the app: one on the app's own
        // port would fail to bind.
        var plain = await _sut.GenerateAsync(Fixtures.ManifestWithDependencyChain(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        var own = plain.Single(j => j.Name == "api").Ports[0].ContainerPort;

        var jobs = await _sut.GenerateAsync(Fixtures.ManifestWithDependencyChain(), Fixtures.EnvConfig(),
            Fixtures.DefaultConsulCfg(upstreamBase: own), TestContext.Current.CancellationToken);

        var api = jobs.Single(j => j.Name == "api");
        api.Upstreams.Select(u => u.LocalBindPort).ShouldBe([own + 1, own + 2], ignoreOrder: true);
        api.Env.Where(kv => kv.Key.StartsWith("NOMAD_UPSTREAM_ADDR_", StringComparison.Ordinal))
            .Select(kv => kv.Value.ToString()).ShouldNotContain($"localhost:{own}");
    }

    [Fact]
    public void UpstreamBasePort_DefaultsBelowNomadsDynamicPortRange()
    {
        new NomadConsulTargetConfig().UpstreamBasePort.ShouldBeLessThan(ConsulJobGenerator.MinDynamicPort);
    }

    [Theory]
    [InlineData(15000, false)]
    [InlineData(19999, true)] // the second upstream is at 20000
    [InlineData(20000, true)]
    public async Task Generate_WarnsWhenAnUpstreamIsInNomadsDynamicPortRange(int upstreamBase, bool warns)
    {
        var logger = new ListLogger();
        await new ConsulJobGenerator(logger).GenerateAsync(Fixtures.ManifestWithDependencyChain(), Fixtures.EnvConfig(),
            Fixtures.DefaultConsulCfg(upstreamBase: upstreamBase), TestContext.Current.CancellationToken);

        var warning = logger.Warnings.FirstOrDefault(w => w.Contains("dynamic port range", StringComparison.Ordinal));
        if (warns)
        {
            warning.ShouldNotBeNull().ShouldContain("api");
        }
        else
        {
            warning.ShouldBeNull();
        }
    }

    private sealed class ListLogger : ILogger<ConsulJobGenerator>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task Generate_InjectsUpstreamEnvVar_ForEachDependency()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        var worker = jobs.Single(j => j.Name == "worker");
        worker.Env.ShouldContainKey("NOMAD_UPSTREAM_ADDR_API");
        worker.Env["NOMAD_UPSTREAM_ADDR_API"].ShouldStartWith("localhost:");
    }

    [Fact]
    public async Task Generate_UpstreamEnvVar_ContainsCorrectPort()
    {
        var cfg = Fixtures.DefaultConsulCfg(upstreamBase: 21000);
        var jobs = await _sut.GenerateAsync(Fixtures.SimpleManifest(), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        var worker = jobs.Single(j => j.Name == "worker");
        worker.Env["NOMAD_UPSTREAM_ADDR_API"].ShouldBe("localhost:21000");
    }

    [Fact]
    public async Task Generate_UpstreamEnvVar_NormalizesHyphens()
    {
        var manifest = new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["my-service"] = new()
                {
                    Type = "project.v0",
                    Bindings = new Dictionary<string, AspireBinding> { ["http"] = new() { ContainerPort = 8080, Protocol = "http" } }
                },
                ["caller"] = new()
                {
                    Type = "project.v0",
                    References = [new AspireReference { Name = "my-service" }]
                }
            }
        };
        var jobs = await _sut.GenerateAsync(manifest, Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        var caller = jobs.Single(j => j.Name == "caller");
        caller.Env.ShouldContainKey("NOMAD_UPSTREAM_ADDR_MY_SERVICE");
    }

    [Fact]
    public async Task Generate_NoUpstreams_WhenNoDependencies()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api"), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].Upstreams.ShouldBeEmpty();
    }

    // ── IsProjectService ──────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_SetsIsProjectService_True_ForProjects()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api", "project.v0"), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].IsProjectService.ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_SetsIsProjectService_False_ForContainers()
    {
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("redis", "container.v0"), Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(), TestContext.Current.CancellationToken);
        jobs[0].IsProjectService.ShouldBeFalse();
    }

    // ── Ingress Gateway ───────────────────────────────────────────────────────

    [Fact]
    public async Task Generate_ExposeViaIngressGateway_False_WhenDisabled()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: false);
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api", "project.v0"), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        jobs[0].ExposeViaIngressGateway.ShouldBeFalse();
    }

    [Fact]
    public async Task Generate_ExposeViaIngressGateway_True_WhenEnabled_AndHasExternalHttpBinding()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        var jobs = await _sut.GenerateAsync(
            Fixtures.SingleService("api", "project.v0", 8080, "http", external: true),
            Fixtures.EnvConfig(),
            cfg, TestContext.Current.CancellationToken);
        jobs[0].ExposeViaIngressGateway.ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_ExposeViaIngressGateway_False_ForInternalHttpBinding()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api", "project.v0", 8080, "http"), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        jobs.ShouldHaveSingleItem().ExposeViaIngressGateway.ShouldBeFalse();
    }

    [Fact]
    public async Task Generate_AddsSingleIngressGatewayJob_NamedFromConfig()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.IngressGatewayName = "my-igw";
        var jobs = await _sut.GenerateAsync(
            Fixtures.SingleService("api", "project.v0", 8080, "http", external: true), Fixtures.EnvConfig(), cfg, TestContext.Current.CancellationToken);
        var gw = jobs.Single(j => j.IsIngressGateway);
        gw.Name.ShouldBe("my-igw");
        gw.IngressListeners.ShouldHaveSingleItem().ServiceName.ShouldBe("api");
    }

    [Fact]
    public async Task Generate_ExposeViaIngressGateway_False_ForContainerWithTcp_EvenWhenEnabled()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        var jobs = await _sut.GenerateAsync(
            Fixtures.SingleService("redis", "container.v0", 6379, "tcp"),
            Fixtures.EnvConfig(),
            cfg, TestContext.Current.CancellationToken);
        jobs[0].ExposeViaIngressGateway.ShouldBeFalse();
    }

    private Task<IReadOnlyList<ConsulJob>> WithGatewayAsync(string resources, ConsulJobGenerator? generator = null)
        => (generator ?? _sut).GenerateAsync(
            System.Text.Json.JsonSerializer.Deserialize<AspireManifest>($$"""{ "resources": {{resources}} }""")!,
            Fixtures.EnvConfig(), Fixtures.DefaultConsulCfg(ingress: true), TestContext.Current.CancellationToken);

    private static (string, int)[] Listeners(IReadOnlyList<ConsulJob> jobs)
        => [.. jobs.Single(j => j.IsIngressGateway).IngressListeners.Select(l => (l.ServiceName, l.Port))];

    [Fact]
    public async Task IngressGateway_ExposesTheExternalEndpoint_NotTheFirstHttpOne()
    {
        var jobs = await WithGatewayAsync("""
            {
              "app": {
                "type": "container.v0", "image": "app:1",
                "bindings": {
                  "admin": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 9000 },
                  "public": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8000, "external": true }
                }
              }
            }
            """);

        // "app" is the admin endpoint's service, which must stay inside the mesh.
        jobs.Single(j => j.Name == "app").Ports.Select(p => (p.ServiceName, p.ContainerPort)).ShouldBe([("app", 9000), ("app-public", 8000)]);
        Listeners(jobs).ShouldBe([("app-public", 8000)]);
    }

    [Fact]
    public async Task IngressGateway_ExposesEveryExternalHttpEndpoint()
        => Listeners(await WithGatewayAsync("""
            {
              "app": {
                "type": "container.v0", "image": "app:1",
                "bindings": {
                  "web": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8000, "external": true },
                  "api": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8001, "external": true },
                  "raw": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 8002, "external": true }
                }
              }
            }
            """)).ShouldBe([("app", 8000), ("app-api", 8001)]);

    [Theory]
    [InlineData(true, true)] // WithExternalHttpEndpoints marks both
    [InlineData(false, true)]
    public async Task IngressGateway_ReachesAProjectOnItsHttpPort(bool httpExternal, bool httpsExternal)
        => Listeners(await WithGatewayAsync($$"""
            {
              "api": {
                "type": "project.v0", "path": "Api.csproj",
                "bindings": {
                  "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": {{(httpExternal ? "true" : "false")}} },
                  "https": { "scheme": "https", "protocol": "tcp", "transport": "http", "external": {{(httpsExternal ? "true" : "false")}} }
                }
              }
            }
            """)).ShouldBe([("api", 8080)]);

    [Fact]
    public async Task IngressGateway_GivesEndpointsOnTheSamePort_PortsOfTheirOwn()
    {
        static string Web(string name, int port) => $$"""
            "{{name}}": {
              "type": "container.v0", "image": "nginx:1",
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": {{port}}, "external": true } }
            }
            """;
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<ConsulJobGenerator>>();

        var jobs = await WithGatewayAsync($"{{ {Web("a", 80)}, {Web("b", 80)}, {Web("c", 81)}, {Web("d", 80)} }}", new ConsulJobGenerator(logger));

        // 81 is c's own port, so b doesn't take it.
        Listeners(jobs).ShouldBe([("a", 80), ("b", 82), ("c", 81), ("d", 83)]);
        logger.ReceivedCalls().Count(c => c.GetArguments()[0] is Microsoft.Extensions.Logging.LogLevel.Warning).ShouldBe(2);
    }
}
