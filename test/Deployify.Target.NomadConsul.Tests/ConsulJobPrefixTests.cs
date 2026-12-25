using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

/// <summary>
/// The <c>jobPrefix</c> setting on Nomad + Consul: Consul's catalog is shared by every Nomad namespace,
/// so the Connect services and the upstreams that reach them carry the prefix too.
/// </summary>
public sealed class ConsulJobPrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ServicesUpstreamsAndTheGateway_StayInTheirEnvironment()
    {
        var manifest = JsonSerializer.Deserialize<AspireManifest>("""
            {
              "resources": {
                "api": {
                  "type": "container.v0", "image": "api:1",
                  "bindings": {
                    "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080, "external": true },
                    "grpc": { "scheme": "tcp", "protocol": "tcp", "targetPort": 9000 }
                  }
                },
                "web": { "type": "container.v0", "image": "web:1", "env": { "API": "{api.bindings.http.url}" } }
              }
            }
            """)!.WithInferredReferences();
        var cfg = Fixtures.DefaultConsulCfg(ingress: true);
        cfg.JobPrefix = "pr-42";
        var env = Fixtures.EnvConfig(consulCfg: cfg);
        using var dir = new Fixtures.TempDir();
        var generator = new ConsulJobGenerator(NullLogger<ConsulJobGenerator>.Instance);

        var jobs = await generator.GenerateAsync(manifest, env, cfg, Ct);
        jobs.Select(j => j.JobId).ShouldBe(["pr-42-api", "pr-42-web", "pr-42-ingress-gateway"]);
        var files = await Task.WhenAll(jobs.Select(j => generator.WriteJobAsync(j, env, cfg, dir.Path, Ct)));
        var (api, web, gateway) = (Group(files[0]), Group(files[1]), Group(files[2]));

        api["Services"]!.AsArray().Select(s => (string)s!["Name"]!).ShouldBe(["pr-42-api", "pr-42-api-grpc"]);
        web["Services"]![0]!["Connect"]!["SidecarService"]!["Proxy"]!["Upstreams"]!.AsArray()
            .Select(u => (string)u!["DestinationName"]!).ShouldBe(["pr-42-api", "pr-42-api-grpc"]);
        ((string)gateway["Services"]![0]!["Name"]!).ShouldBe("pr-42-ingress-gateway");
        ((string)gateway["Services"]![0]!["Connect"]!["Gateway"]!["Ingress"]!["Listeners"]![0]!["Services"]![0]!["Name"]!).ShouldBe("pr-42-api");

        // The app reads the same variable in every environment.
        web["Tasks"]![0]!["Env"]!.AsObject().ShouldContainKey("NOMAD_UPSTREAM_ADDR_API");
        ((string)JsonNode.Parse(File.ReadAllText(files[2]))!["Job"]!["Meta"]![NomadJobNames.PrefixMetaKey]!).ShouldBe("pr-42");
    }

    private static JsonNode Group(string file) => JsonNode.Parse(File.ReadAllText(file))!["Job"]!["TaskGroups"]![0]!;
}
