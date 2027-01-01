using System;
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

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>HTTP probes: the AppHost's <c>WithHttpProbe</c>, the environment's paths, and a service's own settings over them.</summary>
public sealed class AcaProbeTests : IDisposable
{
    private readonly AcaFixtures.TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static AspireBinding Http(int port, string scheme = "http", string transport = "http")
        => new() { Scheme = scheme, Protocol = "tcp", Transport = transport, TargetPort = port };

    private static AspireManifest Manifest(Dictionary<string, AspireBinding>? bindings, params ResourceProbe[] probes)
    {
        var manifest = AcaFixtures.SingleService("api");
        manifest.Resources["api"].Bindings = bindings;
        if (probes.Length > 0)
        {
            manifest.Resources["api"].Annotations = new()
            {
                [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = JsonSerializer.Serialize(probes, ResourceProbe.JsonOptions)
            };
        }

        return manifest;
    }

    private static Dictionary<string, AspireBinding> Web() => new() { ["http"] = Http(8080) };

    private static EnvironmentConfig Config(string extra = "")
    {
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = JsonDocument.Parse($$"""{ "subscriptionId": "s", "resourceGroup": "test-rg" {{extra}} }""").RootElement;
        return config;
    }

    private const string Paths = ", \"healthCheckPath\": \"/health\", \"healthCheckLivenessPath\": \"alive\"";

    /// <summary>The probes of the planned spec, by type: path, or "tcp".</summary>
    private async Task<Dictionary<string, JsonElement>> ProbesAsync(AspireManifest manifest, EnvironmentConfig? config = null)
    {
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance)
        {
            Runner = new FakeProcessRunner().When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
        };
        await target.PlanAsync(manifest, config ?? Config(), _dir.Path, Ct);
        var container = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_dir.Path, "api.containerapp.json"), Ct)).RootElement
            .GetProperty("properties").GetProperty("template").GetProperty("containers")[0];
        return container.TryGetProperty("probes", out var probes)
            ? probes.EnumerateArray().ToDictionary(p => p.GetProperty("type").GetString()!, p => p)
            : [];
    }

    private static (string Path, int Port, string Scheme) Call(JsonElement probe)
    {
        var get = probe.GetProperty("httpGet");
        return (get.GetProperty("path").GetString()!, get.GetProperty("port").GetInt32(), get.GetProperty("scheme").GetString()!);
    }

    [Fact]
    public async Task WithoutAny_ContainerAppsIsLeftToAddItsOwn()
        => (await ProbesAsync(Manifest(Web()))).ShouldBeEmpty();

    [Fact]
    public async Task TheAppHostsProbes_AreTheContainers()
    {
        var probes = await ProbesAsync(Manifest(Web(),
            new ResourceProbe("startup", "http", "/started") { InitialDelaySeconds = 15, PeriodSeconds = 5, TimeoutSeconds = 2, FailureThreshold = 30, SuccessThreshold = 1 },
            new ResourceProbe("readiness", "http", "ready") { InitialDelaySeconds = 0 },
            new ResourceProbe("liveness", "http", "/alive")));

        probes.Keys.ShouldBe(["Liveness", "Readiness", "Startup"]);
        Call(probes["Startup"]).ShouldBe(("/started", 8080, "HTTP"));
        probes["Startup"].GetProperty("initialDelaySeconds").GetInt32().ShouldBe(15);
        probes["Startup"].GetProperty("failureThreshold").GetInt32().ShouldBe(30);
        Call(probes["Readiness"]).ShouldBe(("/ready", 8080, "HTTP"));
        probes["Readiness"].TryGetProperty("initialDelaySeconds", out _).ShouldBeFalse(); // Container Apps has no 0
    }

    [Fact]
    public async Task AProbeOnAProjectsHttpsEndpoint_CallsTheHttpOne_SinceTheContainerServesNoTls()
    {
        Call((await ProbesAsync(Manifest(new() { ["https"] = Http(8443, "https"), ["http"] = Http(8080) },
            new ResourceProbe("liveness", "https", "/alive"))))["Liveness"]).ShouldBe(("/alive", 8080, "HTTP"));
        Call((await ProbesAsync(Manifest(new() { ["https"] = Http(8443, "https") },
            new ResourceProbe("liveness", "https", "/alive"))))["Liveness"]).ShouldBe(("/alive", 8443, "HTTPS"));
    }

    [Fact]
    public async Task AProbeOnAContainersHttpsEndpoint_StaysOnHttps_SinceItBringsItsOwnTls()
    {
        var manifest = Manifest(new() { ["https"] = Http(8443, "https"), ["http"] = Http(8080) }, new ResourceProbe("liveness", "https", "/alive"));
        manifest.Resources["api"].Type = "container.v0";
        manifest.Resources["api"].Image = "docker.io/library/nginx:latest";

        Call((await ProbesAsync(manifest))["Liveness"]).ShouldBe(("/alive", 8443, "HTTPS"));
    }

    [Fact]
    public async Task AProbeOnAnotherEndpoint_CallsItsPort()
        => Call((await ProbesAsync(Manifest(new() { ["http"] = Http(8080), ["admin"] = Http(9090) },
            new ResourceProbe("readiness", "admin", "/ready"))))["Readiness"]).ShouldBe(("/ready", 9090, "HTTP"));

    [Fact]
    public async Task TheEnvironmentsPaths_AreForTheTypesTheAppHostLeavesOut()
    {
        var probes = await ProbesAsync(Manifest(Web(), new ResourceProbe("readiness", "http", "/ready")), Config(Paths));

        Call(probes["Readiness"]).Path.ShouldBe("/ready");
        Call(probes["Liveness"]).Path.ShouldBe("/alive");
        probes.ShouldNotContainKey("Startup");
    }

    [Fact]
    public async Task TheEnvironmentsPaths_SkipServicesThatCantAnswerThem()
    {
        (await ProbesAsync(Manifest(null), Config(Paths))).ShouldBeEmpty();
        (await ProbesAsync(Manifest(new() { ["tcp"] = new() { Scheme = "tcp", Protocol = "tcp", Transport = "tcp", TargetPort = 6379 } }), Config(Paths))).ShouldBeEmpty();
        (await ProbesAsync(Manifest(new() { ["http"] = Http(8080, transport: "http2") }), Config(Paths))).ShouldBeEmpty(); // gRPC
    }

    [Fact]
    public async Task AServicesSettings_ReplaceTheProbeOfTheirType_Whole()
    {
        var probes = await ProbesAsync(Manifest(Web(), new ResourceProbe("readiness", "http", "/ready"), new ResourceProbe("liveness", "http", "/alive")),
            Config(""", "services": { "api": { "container": { "probes": [ { "type": "liveness", "tcpSocket": { "port": 8080 } } ] } } }"""));

        Call(probes["Readiness"]).Path.ShouldBe("/ready");
        probes["liveness"].TryGetProperty("httpGet", out _).ShouldBeFalse();
        probes.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ProbesThatCantWork_StopPlan()
    {
        (await Should.ThrowAsync<InvalidOperationException>(() => ProbesAsync(Manifest(Web(),
            new ResourceProbe("readiness", "http", "/") { InitialDelaySeconds = 90 })))).Message.ShouldContain("at most 60");
        (await Should.ThrowAsync<InvalidOperationException>(() => ProbesAsync(Manifest(Web(),
            new ResourceProbe("readiness", "gone", "/"))))).Message.ShouldContain("isn't in the manifest");
    }

    [Fact]
    public async Task ARunOnceJob_HasNoProbes()
    {
        var cfg = new AcaTargetConfig { SubscriptionId = "s", HealthCheckPath = "/health" };
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(Manifest(Web(), new ResourceProbe("liveness", "http", "/alive")), Config(), cfg, Ct)).Single();

        (await File.ReadAllTextAsync(await generator.WriteJobSpecAsync(app, Config(), cfg, _dir.Path, TimeSpan.FromMinutes(5), Ct), Ct)).ShouldNotContain("probes");
    }
}
