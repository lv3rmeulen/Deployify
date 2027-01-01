using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Deployify.Target.Nomad.Api;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

/// <summary>What the generated Consul Connect job file says (the job API's JSON).</summary>
public sealed class ConsulJobFileContentTests
{
    private readonly ConsulJobGenerator _sut = new(NullLogger<ConsulJobGenerator>.Instance);

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<NomadJobJson> JobAsync(
        AspireManifest manifest, string? name = null, NomadConsulTargetConfig? cfg = null, EnvironmentConfig? config = null)
    {
        using var dir = new Fixtures.TempDir();
        cfg ??= Fixtures.DefaultConsulCfg();
        config ??= Fixtures.EnvConfig();
        var jobs = await _sut.GenerateAsync(manifest, config, cfg, Ct);
        var job = name is null ? jobs[0] : jobs.Single(j => j.Name == name);
        return await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(job, config, cfg, dir.Path, Ct));
    }

    private Task<NomadJobJson> SingleAsync(string service, NomadConsulTargetConfig? cfg = null, EnvironmentConfig? config = null)
        => JobAsync(Fixtures.SingleService(service), cfg: cfg, config: config);

    /// <summary>Redis as Aspire writes it: a shell reads the password from the environment.</summary>
    private const string RedisManifest = """
        {
          "resources": {
            "cache-password": {
              "type": "parameter.v0", "value": "{cache-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "cache": {
              "type": "container.v0", "image": "docker.io/library/redis:7.4", "entrypoint": "/bin/sh",
              "args": ["-c", "redis-server --requirepass $REDIS_PASSWORD"],
              "env": { "REDIS_PASSWORD": "{cache-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } }
            }
          }
        }
        """;

    [Theory]
    [InlineData(ContainerRuntime.Docker)]
    [InlineData(ContainerRuntime.Podman)]
    public async Task AContainersEntrypoint_ReplacesTheImages_AndGetsTheArgs(ContainerRuntime runtime)
    {
        // Without it the image's own entrypoint got "-c", and Aspire's Redis didn't start.
        var config = Fixtures.EnvConfig();
        config.ContainerRuntime = runtime;
        config.Parameters["cache-password"] = "hunter2";

        var job = await JobAsync(JsonSerializer.Deserialize<AspireManifest>(RedisManifest)!, config: config);

        NomadJobJson.Strings(job.Config()["entrypoint"]).ShouldBe(["/bin/sh"]);
        NomadJobJson.Strings(job.Config()["args"]).ShouldBe(["-c", "redis-server --requirepass $REDIS_PASSWORD"]);
        job.Text.ShouldNotContain("hunter2");
    }

    [Fact]
    public async Task WithoutAnEntrypoint_TheImagesIsKept()
        => (await SingleAsync("api")).Config().ContainsKey("entrypoint").ShouldBeFalse();

    [Fact]
    public async Task ShellSyntaxInArgs_ReachesTheShell_AndNomadFillsInWhatItKnows()
    {
        var manifest = JsonSerializer.Deserialize<AspireManifest>("""
            {
              "resources": {
                "app": {
                  "type": "container.v0", "image": "app:1", "entrypoint": "/bin/sh",
                  "args": ["-c", "serve --port ${PORT:-8080} --name ${NAME}", "%{http_code}"],
                  "env": { "NAME": "x" }
                }
              }
            }
            """)!;

        var job = await JobAsync(manifest, config: Fixtures.EnvConfig());

        NomadJobJson.Strings(job.Config()["args"]).ShouldBe(["-c", "serve --port $${PORT:-8080} --name ${NAME}", "%%{http_code}"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IngressGateway_FollowsAutoRevertAndTheUpdateTimings_WithoutCanaries(bool autoRevert)
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.AutoRevert = autoRevert;
        cfg.Update = new NomadUpdateSettings { HealthyDeadline = "20m", ProgressDeadline = "30m" };
        var config = Fixtures.EnvConfig(consulCfg: cfg);
        config.Rollout = new RolloutConfig { Strategy = RolloutStrategyKind.BlueGreen };

        var gateway = await JobAsync(Fixtures.SingleService("api", "project.v0", 8080, "http", external: true), "ingress-gateway", cfg, config);

        var update = gateway.Group["Update"]!.AsObject();
        ((bool)update["AutoRevert"]!).ShouldBe(autoRevert);
        ((long)update["MinHealthyTime"]!).ShouldBe(NomadJobJson.Seconds(30));
        ((long)update["HealthyDeadline"]!).ShouldBe(NomadJobJson.Seconds(20 * 60));
        ((long)update["ProgressDeadline"]!).ShouldBe(NomadJobJson.Seconds(30 * 60));
        // It takes fixed host ports, which a canary would need too.
        update.ContainsKey("Canary").ShouldBeFalse();
    }

    [Fact]
    public async Task IngressGatewayResources_ComeFromTheServicesSettings_AndKeepNomadsOtherGatewayDefaults()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.Services = new() { ["ingress-gateway"] = new() { Memory = 256, MemoryMax = 512 } };

        var gateway = (await GatewayAsync(cfg)).ShouldNotBeNull();

        var task = gateway.Service!["Connect"]!["SidecarTask"]!;
        ((int?)task["Resources"]!["CPU"]).ShouldBe(250);
        ((int?)task["Resources"]!["MemoryMB"]).ShouldBe(256);
        ((int?)task["Resources"]!["MemoryMaxMB"]).ShouldBe(512);
        // Nomad would replace these with an ordinary task's defaults if they were left out.
        ((int?)task["LogConfig"]!["MaxFiles"]).ShouldBe(2);
        ((int?)task["LogConfig"]!["MaxFileSizeMB"]).ShouldBe(2);
        ((long)task["ShutdownDelay"]!).ShouldBe(NomadJobJson.Seconds(5));
    }

    [Fact]
    public async Task IngressGatewayResources_AreLeftToNomad_WhenTheyArentSet()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.DefaultMemory = 1024;
        cfg.Services = new() { ["api"] = new() { Memory = 512 } };

        (await GatewayAsync(cfg))!.Service!["Connect"]!.AsObject().ContainsKey("SidecarTask").ShouldBeFalse();
    }

    [Fact]
    public async Task IngressGatewayResources_NomadWouldTurnDown_NameTheSetting()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.Services = new() { ["ingress-gateway"] = new() { Memory = 5 } };

        (await Should.ThrowAsync<System.FormatException>(() => GatewayAsync(cfg)))
            .Message.ShouldContain("services.ingress-gateway.memory");
    }

    // ── Structure ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Job_IsNamedAfterTheService()
    {
        var job = await SingleAsync("myapp");

        ((string?)job.Job["ID"]).ShouldBe("myapp");
        ((string?)job.Group["Name"]).ShouldBe("myapp");
        ((string?)job.Task()["Name"]).ShouldBe("myapp");
    }

    [Fact]
    public async Task Type_IsService() => ((string?)(await SingleAsync("api")).Job["Type"]).ShouldBe("service");

    [Fact]
    public async Task Namespace_ComesFromConfig()
        => ((string?)(await SingleAsync("api", Fixtures.DefaultConsulCfg(ns: "staging"))).Job["Namespace"]).ShouldBe("staging");

    [Fact]
    public async Task Datacenters_ComeFromConfig()
        => NomadJobJson.Strings((await SingleAsync("api", Fixtures.DefaultConsulCfg(dc: "eu-west-1"))).Job["Datacenters"])
            .ShouldBe(["eu-west-1"]);

    [Fact]
    public async Task Driver_IsDocker() => ((string?)(await SingleAsync("api")).Task()["Driver"]).ShouldBe("docker");

    [Fact]
    public async Task Driver_IsPodman_WhenRuntimeIsPodman()
    {
        var config = Fixtures.EnvConfig();
        config.ContainerRuntime = ContainerRuntime.Podman;

        var job = await SingleAsync("api", config: config);

        job.Tasks.ShouldAllBe(t => (string?)t!["Driver"] == "podman");
    }

    [Fact]
    public async Task Image_HasTheTag()
        => ((string?)(await SingleAsync("api", config: Fixtures.EnvConfig(registry: "reg.io/app", tag: "v2"))).Config()["image"])
            .ShouldBe("reg.io/app/api:v2");

    [Fact]
    public async Task Count_ComesFromTheServiceOverride()
    {
        var config = Fixtures.EnvConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 3 };

        ((int?)(await SingleAsync("myapp", config: config)).Group["Count"]).ShouldBe(3);
    }

    // ── Volumes ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Volumes_AreHostVolumesOfTheGroup_MountedIntoTheTask()
    {
        var manifest = System.Text.Json.JsonSerializer.Deserialize<AspireManifest>("""
            {
              "resources": {
                "pg": {
                  "type": "container.v0",
                  "image": "docker.io/library/postgres:17.6",
                  "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } },
                  "volumes": [ { "name": "pg-data", "target": "/var/lib/postgresql/data", "readOnly": false } ]
                }
              }
            }
            """)!;

        var pg = await JobAsync(manifest);

        var volume = pg.Group["Volumes"]!["pg-data"]!;
        ((string?)volume["Type"]).ShouldBe("host");
        ((string?)volume["Source"]).ShouldBe("pg-data");
        var mount = pg.Task()["VolumeMounts"]!.AsArray().Single()!;
        ((string?)mount["Volume"]).ShouldBe("pg-data");
        ((string?)mount["Destination"]).ShouldBe("/var/lib/postgresql/data");
    }

    // ── Bridge networking ─────────────────────────────────────────────────────

    [Fact]
    public async Task Network_IsBridge() => ((string?)(await SingleAsync("api")).Network!["Mode"]).ShouldBe("bridge");

    [Fact]
    public async Task NoPortIsMappedToTheHost_SoTheSidecarIsTheOnlyWayIn()
    {
        var job = await SingleAsync("api");

        job.Network!.ContainsKey("ReservedPorts").ShouldBeFalse();
        job.Network.ContainsKey("DynamicPorts").ShouldBeFalse();
        job.Config().ContainsKey("ports").ShouldBeFalse();
    }

    // ── Consul service + Connect ──────────────────────────────────────────────

    [Fact]
    public async Task Service_IsNamedAfterTheJob_AndRegistersTheContainerPort()
    {
        var service = (await SingleAsync("myapi")).Service!;

        ((string?)service["Name"]).ShouldBe("myapi");
        ((string?)service["PortLabel"]).ShouldBe("8080");
    }

    [Fact]
    public async Task Service_HasAConnectSidecar()
        => (await SingleAsync("api")).Service!["Connect"]!["SidecarService"].ShouldNotBeNull();

    [Fact]
    public async Task TcpCheck_ConnectsToTheAllocationsOwnAddress()
    {
        var check = (await SingleAsync("api")).Check!;

        ((string?)check["Type"]).ShouldBe("tcp");
        ((string?)check["AddressMode"]).ShouldBe("alloc");
        ((string?)check["PortLabel"]).ShouldBe("8080");
        check.ContainsKey("Expose").ShouldBeFalse();
    }

    [Fact]
    public async Task HttpCheck_IsExposedThroughTheSidecar()
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.HealthCheckType = "http";
        cfg.HealthCheckPath = "/healthz";

        var check = (await SingleAsync("api", cfg)).Check!;

        ((string?)check["Type"]).ShouldBe("http");
        ((string?)check["Path"]).ShouldBe("/healthz");
        ((bool?)check["Expose"]).ShouldBe(true);
        check.ContainsKey("PortLabel").ShouldBeFalse();
    }

    // ── Every binding through the mesh ────────────────────────────────────────

    private const string TwoBindingsJson = """
        {
          "resources": {
            "api": {
              "type": "container.v0",
              "image": "api:1",
              "bindings": {
                "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 },
                "grpc": { "scheme": "http", "protocol": "tcp", "transport": "http2", "targetPort": 5001 }
              }
            },
            "web": {
              "type": "container.v0",
              "image": "web:1",
              "env": {
                "API_HTTP": "{api.bindings.http.url}",
                "API_GRPC": "{api.bindings.grpc.url}",
                "API_GRPC_PORT": "{api.bindings.grpc.port}"
              },
              "references": [ { "name": "api" } ]
            }
          }
        }
        """;

    private static AspireManifest TwoBindings() => System.Text.Json.JsonSerializer.Deserialize<AspireManifest>(TwoBindingsJson)!;

    [Fact]
    public async Task EachFurtherBinding_IsAConnectServiceOfItsOwn()
    {
        var api = await JobAsync(TwoBindings(), "api");

        var services = api.Group["Services"]!.AsArray();
        services.Select(s => ((string)s!["Name"]!, (string)s["PortLabel"]!)).ShouldBe([("api", "8080"), ("api-grpc", "5001")]);
        services[1]!["Connect"]!["SidecarService"].ShouldNotBeNull();
        services[1]!.AsObject().ContainsKey("Checks").ShouldBeFalse();
    }

    [Fact]
    public async Task AReferenceToAFurtherBinding_GoesThroughItsOwnUpstream()
    {
        var web = await JobAsync(TwoBindings(), "web");

        var upstreams = web.Service!["Connect"]!["SidecarService"]!["Proxy"]!["Upstreams"]!.AsArray();
        upstreams.Select(u => ((string)u!["DestinationName"]!, (int)u["LocalBindPort"]!)).ShouldBe([("api", 15000), ("api-grpc", 15001)]);
        ((string?)web.Env()!["API_HTTP"]).ShouldBe("http://localhost:15000");
        ((string?)web.Env()!["API_GRPC"]).ShouldBe("http://localhost:15001");
        ((string?)web.Env()!["API_GRPC_PORT"]).ShouldBe("15001");
        ((string?)web.Env()!["NOMAD_UPSTREAM_ADDR_API_GRPC"]).ShouldBe("localhost:15001");
    }

    // ── Upstreams ─────────────────────────────────────────────────────────────

    private static string[] UpstreamNames(NomadJobJson job)
        => [.. (job.Service?["Connect"]?["SidecarService"]?["Proxy"]?["Upstreams"]?.AsArray() ?? [])
            .Select(u => (string)u!["DestinationName"]!)];

    [Fact]
    public async Task Upstream_PerDependency_OnTheNextLoopbackPort()
    {
        var worker = await JobAsync(Fixtures.SimpleManifest(), "worker", Fixtures.DefaultConsulCfg(upstreamBase: 15000));

        var upstream = worker.Service!["Connect"]!["SidecarService"]!["Proxy"]!["Upstreams"]!.AsArray().Single()!;
        ((string?)upstream["DestinationName"]).ShouldBe("api");
        ((int?)upstream["LocalBindPort"]).ShouldBe(15000);
    }

    [Fact]
    public async Task Upstreams_ForEveryDependency()
    {
        var api = await JobAsync(Fixtures.ManifestWithDependencyChain(), "api", Fixtures.DefaultConsulCfg(upstreamBase: 15000));

        var upstreams = api.Service!["Connect"]!["SidecarService"]!["Proxy"]!["Upstreams"]!.AsArray();
        upstreams.Select(u => ((string)u!["DestinationName"]!, (int)u["LocalBindPort"]!))
            .ShouldBe([("redis", 15000), ("db", 15001)], ignoreOrder: true);
    }

    [Fact]
    public async Task NoUpstreams_WhenNoDependencies() => UpstreamNames(await SingleAsync("api")).ShouldBeEmpty();

    [Fact]
    public async Task Service_WithUpstreamsButNoPorts_StillGetsASidecar_WithoutAPort()
    {
        // worker has no bindings but depends on api.
        var worker = await JobAsync(Fixtures.SimpleManifest(), "worker");

        var service = worker.Service!;
        service["Connect"]!["SidecarService"].ShouldNotBeNull();
        service.ContainsKey("PortLabel").ShouldBeFalse();
        service.ContainsKey("Checks").ShouldBeFalse();
    }

    [Fact]
    public async Task NoService_WhenNoPortsAndNoUpstreams()
    {
        var manifest = new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["cache"] = new() { Type = "container.v0", Image = "docker.io/library/redis:7" }
            }
        };

        (await JobAsync(manifest)).Group.ContainsKey("Services").ShouldBeFalse();
    }

    // ── Env vars ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Env_HoldsTheServicesVariables()
        => ((string?)(await JobAsync(Fixtures.SimpleManifest(), "api")).Env()!["ASPNETCORE_ENVIRONMENT"]).ShouldBe("Production");

    [Fact]
    public async Task Env_HasTheUpstreamAddress()
        => ((string?)(await JobAsync(Fixtures.SimpleManifest(), "worker", Fixtures.DefaultConsulCfg(upstreamBase: 15000)))
            .Env()!["NOMAD_UPSTREAM_ADDR_API"]).ShouldBe("localhost:15000");

    // ── Resources ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Resources_HaveTheDefaults()
    {
        var resources = (await SingleAsync("api")).Task()["Resources"]!;

        ((int?)resources["CPU"]).ShouldBe(256);
        ((int?)resources["MemoryMB"]).ShouldBe(256);
    }

    [Fact]
    public async Task Resources_ComeFromConfig()
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.DefaultCpu = 512;
        cfg.DefaultMemory = 1024;

        var resources = (await SingleAsync("api", cfg)).Task()["Resources"]!;

        ((int?)resources["CPU"]).ShouldBe(512);
        ((int?)resources["MemoryMB"]).ShouldBe(1024);
    }

    // ── Ingress Gateway ───────────────────────────────────────────────────────

    private async Task<NomadJobJson?> GatewayAsync(NomadConsulTargetConfig cfg)
    {
        using var dir = new Fixtures.TempDir();
        var jobs = await _sut.GenerateAsync(
            Fixtures.SingleService("api", "project.v0", 8080, "http", external: true), Fixtures.EnvConfig(), cfg, Ct);
        var gw = jobs.SingleOrDefault(j => j.IsIngressGateway);
        return gw is null ? null : await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(gw, Fixtures.EnvConfig(), cfg, dir.Path, Ct));
    }

    [Fact]
    public async Task IngressGateway_HasAListenerPerExposedService_WhenEnabled()
    {
        var gw = (await GatewayAsync(Fixtures.DefaultConsulCfg(ingress: true))).ShouldNotBeNull();

        var listener = gw.Service!["Connect"]!["Gateway"]!["Ingress"]!["Listeners"]!.AsArray().Single()!;
        ((int?)listener["Port"]).ShouldBe(8080);
        ((string?)listener["Protocol"]).ShouldBe("tcp");
        ((string?)listener["Services"]![0]!["Name"]).ShouldBe("api");
        var port = gw.Network!["ReservedPorts"]!.AsArray().Single()!;
        ((string?)port["Label"]).ShouldBe("inbound_api");
        ((int?)port["Value"]).ShouldBe(8080);
        ((int?)port["To"]).ShouldBe(8080);
        gw.Group.ContainsKey("Tasks").ShouldBeFalse();
    }

    [Fact]
    public async Task IngressGateway_IsNotGenerated_WhenDisabled()
        => (await GatewayAsync(Fixtures.DefaultConsulCfg(ingress: false))).ShouldBeNull();

    [Fact]
    public async Task IngressGateway_TakesTheConfiguredName()
    {
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.IngressGatewayName = "my-igw";

        ((string?)(await GatewayAsync(cfg))!.Job["ID"]).ShouldBe("my-igw");
    }

    // ── File output ───────────────────────────────────────────────────────────

    [Fact]
    public async Task WriteJob_CreatesFile_WithJobName()
    {
        using var dir = new Fixtures.TempDir();
        var cfg = Fixtures.DefaultConsulCfg();
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("myservice"), Fixtures.EnvConfig(), cfg, Ct);

        var path = await _sut.WriteJobAsync(jobs[0], Fixtures.EnvConfig(), cfg, dir.Path, Ct);

        File.Exists(path).ShouldBeTrue();
        path.ShouldEndWith("myservice.nomad.json");
        jobs[0].JobFilePath.ShouldBe(path);
    }

    [Fact]
    public async Task WriteJob_GeneratesAllServices()
    {
        using var dir = new Fixtures.TempDir();
        var cfg = Fixtures.DefaultConsulCfg();
        var config = Fixtures.EnvConfig();
        foreach (var job in await _sut.GenerateAsync(Fixtures.SimpleManifest(), config, cfg, Ct))
        {
            await _sut.WriteJobAsync(job, config, cfg, dir.Path, Ct);
        }

        Directory.GetFiles(dir.Path, "*.nomad.json").Length.ShouldBe(3);
    }

    [Fact]
    public async Task WriteJob_IsIdempotent()
    {
        using var dir = new Fixtures.TempDir();
        var cfg = Fixtures.DefaultConsulCfg();
        var config = Fixtures.EnvConfig();
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, cfg, Ct);

        var path1 = await _sut.WriteJobAsync(jobs[0], config, cfg, dir.Path, Ct);
        var first = await File.ReadAllTextAsync(path1, Ct);
        var path2 = await _sut.WriteJobAsync(jobs[0], config, cfg, dir.Path, Ct);

        path1.ShouldBe(path2);
        (await File.ReadAllTextAsync(path2, Ct)).ShouldBe(first);
        Directory.GetFiles(dir.Path).Length.ShouldBe(1);
    }

    [Fact]
    public async Task Resources_ComeFromTheServicesSettings()
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.Services = new() { ["api"] = new() { Cpu = 1000, MemoryMax = 512 } };

        var resources = (await JobAsync(Fixtures.SimpleManifest(), "api", cfg)).Task()["Resources"]!;

        ((int?)resources["CPU"]).ShouldBe(1000);
        ((int?)resources["MemoryMB"]).ShouldBe(256);
        ((int?)resources["MemoryMaxMB"]).ShouldBe(512);
    }

    [Fact]
    public async Task DaprSidecarResources_ComeFromTheServicesDaprSettings()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.DefaultDaprCpu = 80;
        cfg.Services = new() { ["api"] = new() { Dapr = new() { Memory = 128 } } };

        var resources = (await JobAsync(manifest, "api", cfg)).Task("api-dapr")["Resources"]!;

        ((int?)resources["CPU"]).ShouldBe(80);
        ((int?)resources["MemoryMB"]).ShouldBe(128);
    }

    /// <summary>A DNS server with the given endpoints, in order.</summary>
    private static AspireManifest Dns(params string[] protocols) => JsonSerializer.Deserialize<AspireManifest>($$"""
        { "resources": { "dns": { "type": "container.v0", "image": "coredns:1", "bindings": {
          {{string.Join(",", protocols.Select(p => $$"""
              "{{p}}": { "scheme": "{{p}}", "protocol": "{{p}}", "transport": "{{p}}", "targetPort": {{(p == "udp" ? 53 : 9153)}} }
              """))}} } } } }
        """)!;

    [Theory]
    [InlineData("udp", null)]
    [InlineData("udp,tcp", "9153")]
    public async Task AUdpPort_HasNoCheck_AndIsWarnedAbout(string protocols, string? checkedPort)
    {
        var log = Substitute.For<ILogger<ConsulJobGenerator>>();
        log.IsEnabled(default).ReturnsForAnyArgs(true);
        var cfg = Fixtures.DefaultConsulCfg();
        using var dir = new Fixtures.TempDir();
        var sut = new ConsulJobGenerator(log);
        var job = (await sut.GenerateAsync(Dns(protocols.Split(',')), Fixtures.EnvConfig(), cfg, Ct)).ShouldHaveSingleItem();

        var file = await NomadJobJson.ReadAsync(await sut.WriteJobAsync(job, Fixtures.EnvConfig(), cfg, dir.Path, Ct));

        var service = file.Group["Services"]!.AsArray()[0]!;
        ((string?)service["Name"]).ShouldBe("dns");
        ((string?)service["Checks"]?[0]!["PortLabel"]).ShouldBe(checkedPort);
        log.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "Log" && (LogLevel)c.GetArguments()[0]! == LogLevel.Warning)
            .Select(c => c.GetArguments()[2]!.ToString()!).ShouldContain(m => m.Contains("dns has a UDP endpoint (udp)"));
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("http", "tcp")] // it speaks no HTTP
    [InlineData("tcp", "tcp")]
    public async Task HealthCheckType_AppliesToAServiceWithoutAnHttpEndpoint(string type, string? expected)
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.HealthCheckType = type;

        ((string?)(await JobAsync(Dns("tcp"), cfg: cfg)).Service!["Checks"]?[0]!["Type"]).ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, 1200)]
    [InlineData("1m", 60)]
    public async Task FailedChecks_DontRestartATask_BeforeItsHealthyDeadline_OrTheGraceSet(string? grace, int seconds)
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.Update = new NomadUpdateSettings { HealthyDeadline = "20m", ProgressDeadline = "30m" };
        cfg.HealthCheckGrace = grace;

        ((long)(await JobAsync(Dns("tcp"), cfg: cfg)).Service!["Checks"]![0]!["CheckRestart"]!["Grace"]!).ShouldBe(NomadJobJson.Seconds(seconds));
    }

    [Fact]
    public async Task AMistypedHealthCheckType_IsAnError()
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.HealthCheckType = "htpp";

        (await Should.ThrowAsync<System.FormatException>(() => JobAsync(Fixtures.SimpleManifest(), "api", cfg))).Message.ShouldContain("'htpp'");
    }

    // ── Registry login ────────────────────────────────────────────────────────

    private static NomadConsulTargetConfig RegistryCfg(RegistryAuthMode mode)
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.RegistryUsername = "bob";
        cfg.RegistryPassword = "s3cr3t";
        cfg.RegistryAuth = mode;
        return cfg;
    }

    [Fact]
    public async Task RegistryPassword_IsReadByTheTask_FromASecret_AndNeverInTheJob()
    {
        var job = await JobAsync(Fixtures.SimpleManifest(), "api", RegistryCfg(RegistryAuthMode.Secret), Fixtures.EnvConfig(registry: "reg.io/myapp"));

        var auth = job.Config()["auth"]!.AsArray().Single()!;
        ((string?)auth["username"]).ShouldBe("bob");
        ((string?)auth["password"]).ShouldBe("${secret.registry.password}");
        ((string?)auth["server_address"]).ShouldBe("https://reg.io");
        var secret = job.Task()["Secrets"]!.AsArray().Single()!;
        ((string?)secret["Name"]).ShouldBe("registry");
        ((string?)secret["Provider"]).ShouldBe("nomad");
        ((string?)secret["Path"]).ShouldBe("nomad/jobs/api/api");
        job.Text.ShouldNotContain("s3cr3t");
    }

    [Fact]
    public async Task RegistryPassword_InTheJobSpec_IsAPlaceholderOnDisk_WithNoSecretBlock()
    {
        var job = await JobAsync(Fixtures.SimpleManifest(), "api", RegistryCfg(RegistryAuthMode.JobSpec), Fixtures.EnvConfig(registry: "reg.io/myapp"));

        ((string?)job.Config()["auth"]!.AsArray().Single()!["password"]).ShouldBe(NomadJobFile.RegistryPasswordPlaceholder);
        job.Task().ContainsKey("Secrets").ShouldBeFalse();
        job.Text.ShouldNotContain("s3cr3t");
    }

    [Fact]
    public async Task RegistryAuth_FromTheClients_LeavesTheAuthBlockOut()
    {
        var job = await JobAsync(Fixtures.SimpleManifest(), "api", RegistryCfg(RegistryAuthMode.Client), Fixtures.EnvConfig(registry: "reg.io/myapp"));

        job.Config().ContainsKey("auth").ShouldBeFalse();
        job.Task().ContainsKey("Secrets").ShouldBeFalse();
    }

    [Fact]
    public async Task AnImageOnAnotherRegistry_GetsNoCredentials()
    {
        // redis:7 comes from Docker Hub, not the registry Deployify pushes to.
        var job = await JobAsync(Fixtures.SimpleManifest(), "redis", RegistryCfg(RegistryAuthMode.Secret), Fixtures.EnvConfig(registry: "reg.io/myapp"));

        job.Config().ContainsKey("auth").ShouldBeFalse();
        job.Task().ContainsKey("Secrets").ShouldBeFalse();
    }

    [Fact]
    public async Task AGrpcApp_IsCalledOverGrpc_OnItsGrpcEndpoint()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080 }, ["grpc"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http2", TargetPort = 5000 } };
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true", ["dapr/app-protocol"] = "grpc" };

        var args = NomadJobJson.Strings((await JobAsync(manifest, "api", Fixtures.DefaultConsulCfg())).Config("api-dapr")["args"]).ToList();

        args[args.IndexOf("--app-port") + 1].ShouldBe("5000");
        args[args.IndexOf("--app-protocol") + 1].ShouldBe("grpc");
    }
}
