using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> reaches the pod, and replaces the environment's probe of the same type.</summary>
public sealed class KubernetesAppHostProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireBinding Http(int port, string scheme = "http")
        => new() { Scheme = scheme, Protocol = "tcp", Transport = "http", TargetPort = port };

    private static AspireManifest Manifest(Dictionary<string, AspireBinding> bindings, string type, params ResourceProbe[] probes)
    {
        var manifest = Fixtures.SingleService("api", type);
        manifest.Resources["api"].Bindings = bindings;
        manifest.Resources["api"].Annotations = new()
        {
            [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = JsonSerializer.Serialize(probes, ResourceProbe.JsonOptions)
        };
        return manifest;
    }

    private static AspireManifest Web(params ResourceProbe[] probes) => Manifest(new() { ["http"] = Http(8080) }, "project.v0", probes);

    /// <summary>The container's probes by name, each as "key=value" pairs with nested keys joined by a dot.</summary>
    private static async Task<Dictionary<string, Dictionary<string, string>>> ProbesAsync(AspireManifest manifest, string type = "tcp")
    {
        using var dir = new TempDir();
        var generator = new KubernetesManifestGenerator();
        var cfg = new KubernetesTargetConfig { NamespacePrefix = "test", HealthCheckType = type };
        var svc = (await generator.GenerateAsync(manifest, Fixtures.KubernetesConfig(), cfg, Ct)).Single();
        var files = await generator.WriteYamlAsync(svc, dir.Path, Ct);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(await File.ReadAllTextAsync(files.Single(f => f.EndsWith("deployment.yaml")), Ct)));
        var container = (YamlMappingNode)yaml.Documents[0].RootNode["spec"]["template"]["spec"]["containers"][0];
        return container.Children.Where(c => c.Key.ToString().EndsWith("Probe"))
            .ToDictionary(c => c.Key.ToString(), c => Flatten((YamlMappingNode)c.Value).ToDictionary(p => p.Key, p => p.Value));
    }

    private static IEnumerable<(string Key, string Value)> Flatten(YamlMappingNode node, string prefix = "")
        => node.Children.SelectMany(c => c.Value is YamlMappingNode inner
            ? Flatten(inner, $"{prefix}{c.Key}.")
            : [($"{prefix}{c.Key}", c.Value.ToString())]);

    [Fact]
    public async Task EachProbe_IsWritten_WithItsOwnTiming()
    {
        var probes = await ProbesAsync(Web(
            new ResourceProbe("startup", "http", "/started") { InitialDelaySeconds = 0, PeriodSeconds = 2, TimeoutSeconds = 3, FailureThreshold = 60, SuccessThreshold = 1 },
            new ResourceProbe("readiness", "http", "health") { SuccessThreshold = 2 },
            new ResourceProbe("liveness", "http", "/alive") { PeriodSeconds = 0 }));

        probes["startupProbe"].ShouldBe(new Dictionary<string, string>
        {
            ["httpGet.path"] = "/started", ["httpGet.port"] = "http", ["initialDelaySeconds"] = "0", ["periodSeconds"] = "2",
            ["timeoutSeconds"] = "3", ["failureThreshold"] = "60", ["successThreshold"] = "1"
        }, ignoreOrder: true);
        probes["readinessProbe"].ShouldBe(new Dictionary<string, string>
        {
            ["httpGet.path"] = "/health", ["httpGet.port"] = "http", ["successThreshold"] = "2"
        }, ignoreOrder: true);
        probes["livenessProbe"].ShouldNotContainKey("periodSeconds", "Kubernetes turns 0 down");
    }

    [Fact]
    public async Task TheTypesTheAppHostLeavesOut_KeepTheEnvironmentsProbe()
    {
        var probes = await ProbesAsync(Web(new ResourceProbe("readiness", "http", "/ready")), "http");

        probes["readinessProbe"]["httpGet.path"].ShouldBe("/ready");
        probes["livenessProbe"].ShouldContainKey("tcpSocket.port");
        probes.ShouldNotContainKey("startupProbe");
    }

    [Fact]
    public async Task None_LeavesOutTheAppHostsProbesToo()
        => (await ProbesAsync(Web(new ResourceProbe("startup", "http", "/a"), new ResourceProbe("readiness", "http", "/b")), "none")).ShouldBeEmpty();

    [Theory]
    [InlineData("project.v0", "http", null)] // its pod has no certificate
    [InlineData("container.v0", "https", "HTTPS")] // brings its own TLS
    public async Task AProbeOnHttps_CallsWhatTheContainerServes(string type, string port, string? scheme)
    {
        var probe = (await ProbesAsync(Manifest(new() { ["https"] = Http(8443, "https"), ["http"] = Http(8080) }, type,
            new ResourceProbe("readiness", "https", "/health"))))["readinessProbe"];

        probe["httpGet.port"].ShouldBe(port);
        probe.GetValueOrDefault("httpGet.scheme").ShouldBe(scheme);
    }

    [Fact]
    public async Task AnEndpointWithALongName_IsCalledByItsPortsName()
    {
        var manifest = Manifest(new() { ["http"] = Http(8080), ["Management_Endpoint_Api"] = Http(9090) }, "project.v0",
            new ResourceProbe("readiness", "Management_Endpoint_Api", "/health"));
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(manifest, Fixtures.KubernetesConfig(),
            new KubernetesTargetConfig { NamespacePrefix = "test" }, Ct)).Single();

        svc.Probes.Single().Port.ShouldBe(svc.Ports.Single(p => p.ContainerPort == 9090).Name);
    }

    [Theory]
    [InlineData("liveness", "http", "only allows 1")]
    [InlineData("startup", "http", "only allows 1")]
    [InlineData("readiness", "admin", "isn't in the manifest")]
    public async Task AProbeKubernetesCantRun_StopsThePlan(string type, string endpoint, string message)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            ProbesAsync(Web(new ResourceProbe(type, endpoint, "/x") { SuccessThreshold = 2 })));

        ex.Message.ReplaceLineEndings(" ").ShouldContain(message);
    }
}
