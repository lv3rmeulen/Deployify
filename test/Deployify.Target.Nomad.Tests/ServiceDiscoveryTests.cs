using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>References to other services are looked up in the service catalog at runtime, not pinned to localhost.</summary>
public sealed class ServiceDiscoveryTests
{
    private const string ManifestJson = """
        {
          "resources": {
            "cache": {
              "type": "container.v0",
              "image": "docker.io/library/redis:7",
              "connectionString": "{cache.bindings.tcp.host}:{cache.bindings.tcp.port}",
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } }
            },
            "api": {
              "type": "container.v0",
              "image": "api:1",
              "env": { "ConnectionStrings__cache": "{cache.connectionString}", "PLAIN": "hello" },
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 } }
            },
            "web": {
              "type": "container.v0",
              "image": "web:1",
              "env": { "services__api__http__0": "{api.bindings.http.url}", "LITERAL": "a{{b" },
              "args": [ "--api", "{api.bindings.http.url}" ]
            }
          }
        }
        """;

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>(ManifestJson)!;

    private readonly JobGenerator _sut = new(NullLogger<JobGenerator>.Instance);

    private static EnvironmentConfig Config(object? extra = null)
        => Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Nomad), "nomad", extra ?? new
        {
            address = "http://localhost:4646", datacenters = new[] { "dc1" }, deploymentMode = "Docker"
        });

    private async Task<(NomadJob Job, NomadJobJson File)> RenderAsync(string name, EnvironmentConfig config)
    {
        using var dir = new TempDir();
        var ct = TestContext.Current.CancellationToken;
        var job = (await _sut.GenerateAsync(Manifest(), config, ct)).Single(j => j.Name == name);
        return (job, await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(job, config, dir.Path, ct)));
    }

    [Fact]
    public async Task Reference_MovesToTemplate_WithNomadServiceLookup()
    {
        var (job, file) = await RenderAsync("web", Config());

        job.Env.Keys.ShouldBe(new[] { "LITERAL" });
        job.DiscoveredEnv["services__api__http__0"]
            .ShouldBe($"http://{ServiceDiscovery.Token("api")}:{ServiceDiscovery.PortToken("api", "http", 8080)}");

        file.Env()!.ContainsKey("services__api__http__0").ShouldBeFalse();
        var template = file.Template().ShouldNotBeNull();
        var data = (string)template["EmbeddedTmpl"]!;
        data.ShouldContain("range nomadService 1 (env \"NOMAD_ALLOC_ID\") \"api\"");
        // The host and the host port come from the same registration: its address, and its port tag.
        data.ShouldContain("{{ range .Tags }}{{ if . | regexMatch \"^deployify-port-http=\" }}{{ $svc0_http = . | replaceAll \"deployify-port-http=\" \"\" }}{{ end }}{{ end }}");
        data.ShouldContain("services__api__http__0={{ print \"http://\" $svc0 \":\" $svc0_http | toJSON }}");
        // Without an instance it reads a variable that doesn't exist, so Nomad doesn't render an empty address.
        data.ShouldContain("{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/web/web/web\" }}{{ end }}{{ end -}}\n");
        ((string?)template["ChangeMode"]).ShouldBe("restart");
    }

    [Fact]
    public async Task ConnectionString_UsesLookedUpHostAndPort()
    {
        var (job, file) = await RenderAsync("api", Config());

        job.Env.Keys.ShouldBe(new[] { "PLAIN" });
        var data = (string)file.Template()!["EmbeddedTmpl"]!;
        data.ShouldContain("ConnectionStrings__cache={{ print $svc0 \":\" $svc0_tcp | toJSON }}");
        data.ShouldContain("\"cache\"");
    }

    [Fact]
    public async Task ConsulProvider_UsesConsulServiceLookup()
    {
        var (_, file) = await RenderAsync("web", Config(new
        {
            datacenters = new[] { "dc1" }, deploymentMode = "Docker", serviceProvider = "consul"
        }));

        var data = (string)file.Template()!["EmbeddedTmpl"]!;
        data.ShouldContain("range service \"api\"");
        // An unhealthy instance is better than none, and lets two services that call each other start.
        data.ShouldContain("{{ if eq $svc0 \"\" }}{{ range service \"api|any\" }}");
        // Of several instances, each caller takes its own, not all of them the last one listed.
        data.Split("{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash $pick0 }}{{ $pick0 = $hash }}")
            .Length.ShouldBe(3);
        data.ShouldContain("{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/web/web/web\" }}{{ end }}{{ end -}}\n");
        data.ShouldNotContain("nomadService");
    }

    [Fact]
    public async Task AServiceSetToRunNoInstance_IsntWaitedFor()
    {
        var config = Config();
        config.ServiceOverrides["api"] = new ServiceOverride { Count = 0 };

        var (_, file) = await RenderAsync("web", config);

        ((string)file.Template()!["EmbeddedTmpl"]!).ShouldNotContain("nomadVar");
    }

    [Fact]
    public async Task TheVariableWaitedOn_IsOneTheTaskMayRead_WithAJobPrefix()
    {
        // Nomad lets a task read nomad/jobs/{job}/{group}/{task} without a policy.
        var (_, file) = await RenderAsync("web", Config(new { datacenters = new[] { "dc1" }, jobPrefix = "pr-7" }));

        ((string?)file.Job["ID"]).ShouldBe("pr-7-web");
        ((string?)file.Group["Name"]).ShouldBe("web");
        ((string?)file.Task()["Name"]).ShouldBe("web");
        ((string)file.Template()!["EmbeddedTmpl"]!).ShouldContain("nomadVar \"nomad/jobs/pr-7-web/web/web\"");
    }

    [Fact]
    public async Task RegisterServicesOff_FallsBackToLocalhost()
    {
        var (job, file) = await RenderAsync("web", Config(new
        {
            datacenters = new[] { "dc1" }, deploymentMode = "Docker", registerServices = false
        }));

        job.DiscoveredEnv.ShouldBeEmpty();
        job.Env["services__api__http__0"].ShouldBe("http://localhost:8080");
        file.Template().ShouldBeNull();
    }

    [Fact]
    public async Task Args_CannotBeTemplated_FallBackToLocalhost()
    {
        var (job, _) = await RenderAsync("web", Config());

        job.Args.ShouldBe(new[] { "--api", "http://localhost:8080" });
    }

    [Fact]
    public void TemplateData_QuotesLiteralTextAndOrdersOutput()
    {
        var data = ServiceDiscovery.TemplateData("web", "web",
            new Dictionary<string, string>
            {
                ["B"] = $"x{{{{y \"q\" #c\n{ServiceDiscovery.Token("b")}",
                ["A"] = $"{ServiceDiscovery.Token("a")}:1"
            },
            new Dictionary<string, string>(), "nomad");

        data.ShouldBe(
            "{{ $svc0 := \"\" }}{{ range nomadService 1 (env \"NOMAD_ALLOC_ID\") \"a\" }}{{ $svc0 = .Address }}{{ end }}" +
            "{{ if eq $svc0 \"\" }}{{ with nomadVar \"nomad/jobs/web/web/web\" }}{{ end }}{{ end -}}\n" +
            "{{ $svc1 := \"\" }}{{ range nomadService 1 (env \"NOMAD_ALLOC_ID\") \"b\" }}{{ $svc1 = .Address }}{{ end }}" +
            "{{ if eq $svc1 \"\" }}{{ with nomadVar \"nomad/jobs/web/web/web\" }}{{ end }}{{ end -}}\n" +
            "A={{ print $svc0 \":1\" | toJSON }}\n" +
            "B={{ print \"x{{y \\\"q\\\" #c\\n\" $svc1 | toJSON }}\n");
    }

    [Fact]
    public void TemplateData_RefusesANameNomadCantReadFromAnEnvFile()
        => Should.Throw<System.InvalidOperationException>(() => ServiceDiscovery.TemplateData("web", "web",
                new Dictionary<string, string> { ["api-url"] = ServiceDiscovery.Token("api") },
                new Dictionary<string, string>(), "nomad"))
            .Message.ShouldContain("'api-url'");

    /// <summary>RabbitMQ with its management page external and AMQP internal, and a caller of both.</summary>
    private static AspireManifest Broker(bool managementExternal = true) => JsonSerializer.Deserialize<AspireManifest>($$"""
        {
          "resources": {
            "mq": {
              "type": "container.v0",
              "image": "rabbitmq:4-management",
              "connectionString": "amqp://{mq.bindings.tcp.host}:{mq.bindings.tcp.port}",
              "bindings": {
                "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5672 },
                "management": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 15672, "external": {{(managementExternal ? "true" : "false")}} }
              }
            },
            "web": {
              "type": "container.v0",
              "image": "web:1",
              "env": { "ConnectionStrings__mq": "{mq.connectionString}", "MQ_ADMIN": "{mq.bindings.management.url}" }
            }
          }
        }
        """)!;

    private async Task<NomadJobJson> BrokerJobAsync(string name, object target, bool managementExternal = true, RolloutConfig? rollout = null)
    {
        using var dir = new TempDir();
        var ct = TestContext.Current.CancellationToken;
        var config = Config(target);
        config.Rollout = rollout;
        var job = (await _sut.GenerateAsync(Broker(managementExternal), config, ct)).Single(j => j.Name == name);
        return await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(job, config, dir.Path, ct));
    }

    [Theory]
    [InlineData("nomad")]
    [InlineData("consul")]
    public async Task PortsOnTwoHostNetworks_AreCalledAtTheirOwnAddress(string provider)
    {
        var target = new { datacenters = new[] { "dc1" }, internalHostNetwork = "private", serviceProvider = provider };

        NomadJobJson.Strings((await BrokerJobAsync("mq", target)).Service!["Tags"]).ShouldBe([
            "deployify-port-tcp=${NOMAD_HOST_PORT_tcp}", "deployify-port-management=${NOMAD_HOST_PORT_management}",
            "deployify-addr-tcp=${NOMAD_HOST_IP_tcp}", "deployify-addr-management=${NOMAD_HOST_IP_management}"
        ]);
        var data = (string)(await BrokerJobAsync("web", target)).Template()!["EmbeddedTmpl"]!;
        data.ShouldContain("ConnectionStrings__mq={{ print \"amqp://\" $addr0_tcp \":\" $svc0_tcp | toJSON }}");
        data.ShouldContain("MQ_ADMIN={{ print \"http://\" $addr0_management \":\" $svc0_management | toJSON }}");
        data.ShouldContain("{{ if . | regexMatch \"^deployify-addr-tcp=\" }}{{ $addr0_tcp = . | replaceAll \"deployify-addr-tcp=\" \"\" }}{{ end }}");
        // An instance from before the address tags still has its own address.
        data.ShouldContain("{{ $addr0_tcp = .Address }}");
    }

    [Fact]
    public async Task PortsOnTwoHostNetworks_AreOnTheCanarysTagsToo()
        => NomadJobJson.Strings((await BrokerJobAsync("mq", new { datacenters = new[] { "dc1" }, internalHostNetwork = "private" },
                rollout: new RolloutConfig { Strategy = RolloutStrategyKind.BlueGreen })).Service!["CanaryTags"])
            .ShouldContain("deployify-addr-tcp=${NOMAD_HOST_IP_tcp}");

    [Theory]
    [InlineData(null, true)]
    [InlineData("private", false)]
    public async Task PortsOnOneHostNetwork_UseTheServicesAddress(string? network, bool managementExternal)
    {
        var target = new { datacenters = new[] { "dc1" }, internalHostNetwork = network };

        NomadJobJson.Strings((await BrokerJobAsync("mq", target, managementExternal)).Service!["Tags"])
            .ShouldAllBe(t => t.StartsWith("deployify-port-"));
        ((string)(await BrokerJobAsync("web", target, managementExternal)).Template()!["EmbeddedTmpl"]!).ShouldNotContain("$addr");
    }

    [Fact]
    public void ABindingsHostToken_WorksInSecretsArgsAndPlanOutput()
    {
        var value = $"{ServiceDiscovery.Token("mq", "tcp")}:{ServiceDiscovery.PortToken("mq", "tcp", 5672)}";

        ServiceDiscovery.HasReference(ServiceDiscovery.Token("mq", "tcp")).ShouldBeTrue();
        ServiceDiscovery.TemplateData("web", "web", new Dictionary<string, string>(), new Dictionary<string, string> { ["MQ"] = value }, "nomad")
            .ShouldContain($" | replaceAll \"{ServiceDiscovery.Token("mq", "tcp")}\" $addr0_tcp");
        ServiceDiscovery.Replace(value, _ => "localhost").ShouldBe("localhost:5672");
        ServiceDiscovery.ForDisplay(value).ShouldBe("<mq via service discovery>:<mq tcp port via service discovery>");
    }

    [Fact]
    public void ForDisplay_ShowsServiceName()
    {
        ServiceDiscovery.ForDisplay($"http://{ServiceDiscovery.Token("api")}:8080")
            .ShouldBe("http://<api via service discovery>:8080");
    }
}
