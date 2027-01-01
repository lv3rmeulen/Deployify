using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as checks in the Connect mesh.</summary>
public sealed class ConsulProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireBinding Http(int port, string scheme = "http")
        => new() { Scheme = scheme, Protocol = "tcp", Transport = "http", TargetPort = port };

    /// <summary>The checks of each of the job's services, by the service's name.</summary>
    private static async Task<Dictionary<string, List<JsonNode>>> ChecksAsync(
        string type, NomadConsulTargetConfig cfg, params ResourceProbe[] probes)
    {
        var manifest = Fixtures.SingleService("api", type);
        manifest.Resources["api"].Bindings = new() { ["http"] = Http(8080), ["https"] = Http(8443, "https"), ["admin"] = Http(9090) };
        manifest.Resources["api"].Annotations = new()
        {
            [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = JsonSerializer.Serialize(probes, ResourceProbe.JsonOptions)
        };
        var generator = new ConsulJobGenerator(NullLogger<ConsulJobGenerator>.Instance);
        var config = Fixtures.EnvConfig();
        using var dir = new Fixtures.TempDir();
        var jobs = await generator.GenerateAsync(manifest, config, cfg, Ct);
        var job = await NomadJobJson.ReadAsync(await generator.WriteJobAsync(jobs[0], config, cfg, dir.Path, Ct));
        return ((JsonArray)job.Group["Services"]!).ToDictionary(s => (string)s!["Name"]!,
            s => (s!["Checks"] as JsonArray ?? []).Select(c => c!).ToList());
    }

    [Fact]
    public async Task EachProbe_GoesThroughTheSidecarOfItsOwnEndpoint()
    {
        var checks = await ChecksAsync("project.v0", Fixtures.DefaultConsulCfg(),
            new ResourceProbe("readiness", "admin", "/health") { SuccessThreshold = 2 }, new ResourceProbe("liveness", "https", "/alive"));

        var liveness = checks["api"].ShouldHaveSingleItem();
        ((string?)liveness["Path"]).ShouldBe("/alive");
        ((bool?)liveness["Expose"]).ShouldBe(true);
        liveness["CheckRestart"].ShouldNotBeNull();
        var readiness = checks["api-admin"].ShouldHaveSingleItem();
        ((bool?)readiness["Expose"]).ShouldBe(true);
        ((int?)readiness["SuccessBeforePassing"]).ShouldBe(2);
        readiness["CheckRestart"].ShouldBeNull();
        checks["api-https"].ShouldBeEmpty("a project serves no TLS, so its http endpoint is called");
    }

    [Fact]
    public async Task AContainersHttps_IsCalledOnTheAllocation_SinceTheSidecarOnlyExposesHttp()
    {
        var check = (await ChecksAsync("container.v0", Fixtures.DefaultConsulCfg(), new ResourceProbe("readiness", "https", "/health")))["api-https"]
            .ShouldHaveSingleItem();

        check["Expose"].ShouldBeNull();
        ((string?)check["AddressMode"]).ShouldBe("alloc");
        ((string?)check["PortLabel"]).ShouldBe("8443");
        ((string?)check["Protocol"]).ShouldBe("https");
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("tcp", false)]
    public async Task TurnedOff_NothingIsChecked(string type, bool register)
    {
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.HealthCheckType = type;
        cfg.RegisterServices = register;

        (await ChecksAsync("project.v0", cfg, new ResourceProbe("readiness", "admin", "/health"), new ResourceProbe("liveness", "http", "/alive")))
            .Values.ShouldAllBe(c => c.Count == 0);
    }
}
