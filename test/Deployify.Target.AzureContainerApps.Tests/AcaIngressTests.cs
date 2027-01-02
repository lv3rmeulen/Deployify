using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// What reaches an app and what keeps it running: HTTP ingress, TCP ingress for services such as Redis
/// and Postgres, and a replica for apps that HTTP traffic can't wake.
/// </summary>
public sealed class AcaIngressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0", Path = "Api/Api.csproj",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { ContainerPort = 8080, Protocol = "http" },
                    ["grpc-metrics"] = new() { ContainerPort = 9090, Protocol = "tcp" }
                },
                Env = new Dictionary<string, string>
                {
                    ["REDIS"] = "{redis.bindings.tcp.host}:{redis.bindings.tcp.port}",
                    ["PG"] = "Host={pg.bindings.tcp.host};Port={pg.bindings.tcp.port}"
                }
            },
            ["worker"] = new() { Type = "project.v0", Path = "Worker/Worker.csproj" },
            ["redis"] = new()
            {
                Type = "container.v0", Image = "docker.io/library/redis:7",
                Bindings = new Dictionary<string, AspireBinding> { ["tcp"] = new() { ContainerPort = 6379, Protocol = "tcp" } }
            },
            ["pg"] = new()
            {
                Type = "container.v0", Image = "docker.io/library/postgres:17",
                Bindings = new Dictionary<string, AspireBinding> { ["tcp"] = new() { ContainerPort = 5432, Protocol = "tcp" } }
            },
            ["dns"] = new()
            {
                Type = "container.v0", Image = "docker.io/coredns/coredns:1",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["dns"] = new() { ContainerPort = 53, Protocol = "udp" },
                    ["metrics"] = new() { ContainerPort = 9153, Protocol = "tcp" }
                }
            }
        }
    };

    private static async Task<Dictionary<string, JsonElement>> SpecsAsync(AcaTargetConfig cfg, EnvironmentConfig? config = null)
    {
        using var dir = new AcaFixtures.TempDir();
        config ??= AcaFixtures.AcaConfig();
        var generator = new AcaManifestGenerator();
        var result = new Dictionary<string, JsonElement>();
        foreach (var app in await generator.GenerateAsync(Manifest(), config, cfg, Ct))
        {
            var path = await generator.WriteAppSpecAsync(app, config, cfg, dir.Path, Ct);
            result[app.Name] = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct)).RootElement.Clone();
        }

        return result;
    }

    private static JsonElement Ingress(JsonElement spec) => spec.GetProperty("properties").GetProperty("configuration").GetProperty("ingress");

    private static bool HasIngress(JsonElement spec) => spec.GetProperty("properties").GetProperty("configuration").TryGetProperty("ingress", out _);

    private static int MinReplicas(JsonElement spec)
        => spec.GetProperty("properties").GetProperty("template").GetProperty("scale").GetProperty("minReplicas").GetInt32();

    // ── TCP services ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ATcpService_GetsInternalTcpIngress_OnThePortItListensOn()
    {
        var specs = await SpecsAsync(new AcaTargetConfig { SubscriptionId = "s" });

        var redis = Ingress(specs["redis"]);
        redis.GetProperty("transport").GetString().ShouldBe("tcp");
        redis.GetProperty("external").GetBoolean().ShouldBeFalse();
        redis.GetProperty("targetPort").GetInt32().ShouldBe(6379);
        redis.GetProperty("exposedPort").GetInt32().ShouldBe(6379);
        Ingress(specs["pg"]).GetProperty("exposedPort").GetInt32().ShouldBe(5432);
    }

    [Fact]
    public async Task OtherApps_ReachATcpService_AtItsNameAndPort()
    {
        var api = (await new AcaManifestGenerator().GenerateAsync(Manifest(), AcaFixtures.AcaConfig(), new AcaTargetConfig(), Ct))
            .Single(a => a.Name == "api");

        api.Env["REDIS"].ShouldBe("redis:6379");
        api.Env["PG"].ShouldBe("Host=pg;Port=5432");
    }

    [Fact]
    public async Task TcpPortsNextToHttp_AreAdditionalPortMappings()
    {
        var api = Ingress((await SpecsAsync(new AcaTargetConfig()))["api"]);

        api.GetProperty("transport").GetString().ShouldBe("auto");
        api.GetProperty("targetPort").GetInt32().ShouldBe(8080);
        var extra = api.GetProperty("additionalPortMappings").EnumerateArray().ShouldHaveSingleItem();
        extra.GetProperty("targetPort").GetInt32().ShouldBe(9090);
        extra.GetProperty("exposedPort").GetInt32().ShouldBe(9090);
        extra.GetProperty("external").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task TheDashboard_TakesTelemetry_OnAnInternalPort()
    {
        var config = AcaFixtures.AcaConfig();
        config.Target = DeploymentTargetType.AzureContainerApps;
        config.DeployDashboard = true;
        var manifest = new AspireManifest { Resources = new() { ["web"] = new() { Type = "project.v1", Path = "Web/Web.csproj" } } }
            .WithDashboardIfEnabled(config).WithDashboardTelemetry(config);

        var apps = await new AcaManifestGenerator().GenerateAsync(manifest, config, new AcaTargetConfig(), Ct);

        apps.Single(a => a.Name == "web").Env["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe("http://aspire-dashboard:18889");
        var otlp = AcaManifestGenerator.AdditionalPorts(apps.Single(a => a.Name == "aspire-dashboard")).ShouldHaveSingleItem();
        otlp.ContainerPort.ShouldBe(18889);
        otlp.IsExternal.ShouldBeFalse();
    }

    [Fact]
    public async Task UdpBindings_AreLeftOut_SinceContainerAppsCarriesOnlyTcp()
    {
        var dns = Ingress((await SpecsAsync(new AcaTargetConfig()))["dns"]);

        dns.GetProperty("targetPort").GetInt32().ShouldBe(9153);
        dns.TryGetProperty("additionalPortMappings", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task IngressNone_GivesNoIngressAtAll()
    {
        var specs = await SpecsAsync(new AcaTargetConfig { IngressType = AcaIngressType.None });

        specs.Values.ShouldAllBe(s => !HasIngress(s));
    }

    // ── Replicas ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AppsThatHttpTrafficCantWake_KeepAReplica()
    {
        // Only HTTP traffic wakes an app that scaled to zero: a worker or a database would never start again.
        var specs = await SpecsAsync(new AcaTargetConfig { MinReplicas = 0 });

        MinReplicas(specs["api"]).ShouldBe(0);
        MinReplicas(specs["worker"]).ShouldBe(1);
        MinReplicas(specs["redis"]).ShouldBe(1);
        MinReplicas(specs["pg"]).ShouldBe(1);
        HasIngress(specs["worker"]).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutHttpIngress_EveryAppKeepsAReplica()
    {
        var specs = await SpecsAsync(new AcaTargetConfig { MinReplicas = 0, IngressType = AcaIngressType.None });

        specs.Values.ShouldAllBe(s => MinReplicas(s) == 1);
    }

    [Fact]
    public async Task AHigherMinimum_AndAMaximumOfZero_AreKept()
    {
        var config = AcaFixtures.AcaConfig();
        config.ServiceOverrides["worker"] = new ServiceOverride { Count = 0 };

        var specs = await SpecsAsync(new AcaTargetConfig { MinReplicas = 2 }, config);
        MinReplicas(specs["redis"]).ShouldBe(2);

        var stopped = await SpecsAsync(new AcaTargetConfig { MinReplicas = 0 }, config);
        MinReplicas(stopped["worker"]).ShouldBe(0);
    }
}
