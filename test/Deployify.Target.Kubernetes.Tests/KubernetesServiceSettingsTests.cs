using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes.Manifests;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>One service's own settings: from the AppHost (through the manifest), and from <c>kubernetes.services</c> over them.</summary>
public sealed class KubernetesServiceSettingsTests
{
    private static async Task<KubernetesServiceManifest> ServiceAsync(
        Action<KubernetesServiceSettings>? appHost = null, string? environment = null, Action<AspireManifest>? change = null, ILogger? logger = null)
    {
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Env = new() { ["GREETING"] = "hi" };
        change?.Invoke(manifest);
        if (appHost is not null)
        {
            var settings = new KubernetesServiceSettings();
            appHost(settings);
            // As AddDeployify writes them, and loading the manifest reads them.
            manifest.Resources["deployify"] = JsonSerializer.Deserialize<AspireResource>(new JsonObject
            {
                ["type"] = "deployify.v0",
                ["settings"] = new JsonObject { [KubernetesServiceSettings.ManifestKey] = new JsonObject { ["api"] = settings.ToManifest() } }
            }.ToJsonString())!;
            manifest = manifest.WithTargetSettings();
            manifest.Resources.Remove("deployify");
        }

        var config = Fixtures.KubernetesConfig();
        config.TargetConfig["kubernetes"] = JsonDocument.Parse(
            $$"""{ "namespacePrefix": "test" {{(environment is null ? "" : $", \"services\": {{ \"api\": {environment} }}")}} }""").RootElement;
        return (await new KubernetesManifestGenerator(logger).GenerateAsync(
            manifest, config, KubernetesDeploymentTarget.GetConfig(config), TestContext.Current.CancellationToken)).Single();
    }

    private static YamlMappingNode Deployment(KubernetesServiceManifest svc)
        => Parse(KubernetesManifestBuilder.ToText(KubernetesManifestBuilder.Build(svc).Single(f => f.FileName == "deployment.yaml").Model));

    private static YamlMappingNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents.Single().RootNode;
    }

    private static YamlNode Pod(KubernetesServiceManifest svc) => Deployment(svc)["spec"]["template"]["spec"];

    private static YamlNode Container(KubernetesServiceManifest svc) => Pod(svc)["containers"][0];

    private static string? Text(YamlNode node, string key)
        => ((YamlMappingNode)node).Children.TryGetValue(new YamlScalarNode(key), out var value) ? value.ToString() : null;

    [Fact]
    public async Task CpuAndMemory_AreTheServicesOwn_AndTheEnvironmentWins()
    {
        var svc = await ServiceAsync(k8s => (k8s.CpuLimit, k8s.MemoryLimit) = ("2", "2Gi"), """{ "memoryLimit": "4Gi" }""");

        var resources = Container(svc)["resources"];
        resources["limits"]["cpu"].ToString().ShouldBe("2");
        resources["limits"]["memory"].ToString().ShouldBe("4Gi");
        resources["requests"]["cpu"].ToString().ShouldBe("100m", "the environment's default");
    }

    [Theory]
    [InlineData("""{ "memoryRequest": "1Gi" }""", "1Gi", "1Gi")] // the default limit of 512Mi is too low
    [InlineData("""{ "memoryLimit": "64Mi" }""", "64Mi", "64Mi")] // the default request of 128Mi is too high
    [InlineData("""{ "memoryRequest": "256Mi" }""", "256Mi", "512Mi")]
    [InlineData("""{ "container": { "resources": { "limits": { "memory": "1Gi" } } } }""", "128Mi", "1Gi")]
    public async Task ARequestAndALimit_AlwaysFit(string environment, string request, string limit)
    {
        var resources = Container(await ServiceAsync(environment: environment))["resources"];

        (resources["requests"]["memory"].ToString(), resources["limits"]["memory"].ToString()).ShouldBe((request, limit));
    }

    [Fact]
    public async Task AnEnvironmentsLimit_BelowTheAppHostsRequest_LowersTheRequest()
    {
        var resources = Container(await ServiceAsync(k8s => k8s.CpuRequest = "1500m", """{ "cpuLimit": "1" }"""))["resources"];

        (resources["requests"]["cpu"].ToString(), resources["limits"]["cpu"].ToString()).ShouldBe(("1", "1"));
    }

    [Theory]
    [InlineData("""{ "cpuLimit": "" }""")]
    [InlineData("""{ "container": { "resources": { "limits": { "cpu": null } } } }""")]
    public async Task ALimit_CanBeLeftOut(string environment)
    {
        var limits = Container(await ServiceAsync(environment: environment))["resources"]["limits"];

        Text(limits, "cpu").ShouldBeNull();
        Text(limits, "memory").ShouldBe("512Mi");
    }

    [Theory]
    [InlineData("250m", 0.25)]
    [InlineData("1.5", 1.5)]
    [InlineData("1Ki", 1024.0)]
    [InlineData("1M", 1_000_000.0)]
    [InlineData("1e3", 1000.0)]
    [InlineData("1GB", null)]
    [InlineData("-1", null)]
    [InlineData("lots", null)]
    public void Quantities_AreReadAsKubernetesDoes(string text, double? expected)
        => ((double?)KubernetesServiceSettings.Quantity(text)).ShouldBe(expected);

    [Fact]
    public async Task ThePod_GetsWhatIsSet_NextToWhatDeployifyWrites()
    {
        var svc = await ServiceAsync(k8s =>
        {
            k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd" };
            k8s.Pod["tolerations"] = new JsonArray(new JsonObject { ["key"] = "gpu", ["operator"] = "Exists" });
            k8s.Pod["terminationGracePeriodSeconds"] = 60;
            k8s.Pod["volumes"] = new JsonArray(new JsonObject { ["name"] = "tmp", ["emptyDir"] = new JsonObject() });
            k8s.Pod["initContainers"] = new JsonArray(new JsonObject { ["name"] = "warm-up", ["image"] = "busybox:1" });
            k8s.Pod["containers"] = new JsonArray(new JsonObject { ["name"] = "proxy", ["image"] = "envoy:1" });
            k8s.Container["volumeMounts"] = new JsonArray(new JsonObject { ["name"] = "tmp", ["mountPath"] = "/tmp" });
            k8s.Container["env"] = new JsonArray(new JsonObject { ["name"] = "PORT", ["value"] = "8080" });
            k8s.PodLabels["team"] = "shop";
            k8s.PodAnnotations["prometheus.io/scrape"] = "true";
            k8s.Deployment["spec"] = new JsonObject { ["minReadySeconds"] = 5 };
        });

        var deployment = Deployment(svc);
        deployment["spec"]["minReadySeconds"].ToString().ShouldBe("5");
        var metadata = deployment["spec"]["template"]["metadata"];
        Text(metadata["labels"], "team").ShouldBe("shop");
        Text(metadata["labels"], "app").ShouldBe("api");
        ((YamlScalarNode)metadata["annotations"]["prometheus.io/scrape"]).Style.ShouldBe(YamlDotNet.Core.ScalarStyle.DoubleQuoted, "a string, not a bool");
        Text(metadata["annotations"], KubernetesServiceManifest.ConfigHashAnnotation).ShouldNotBeNull();

        var pod = Pod(svc);
        pod["nodeSelector"]["disk"].ToString().ShouldBe("ssd");
        pod["tolerations"][0]["key"].ToString().ShouldBe("gpu");
        ((YamlScalarNode)pod["terminationGracePeriodSeconds"]).Style.ShouldBe(YamlDotNet.Core.ScalarStyle.Plain, "a number");
        pod["volumes"][0]["emptyDir"].ShouldBeOfType<YamlMappingNode>();
        pod["initContainers"][0]["name"].ToString().ShouldBe("warm-up");
        ((YamlSequenceNode)pod["containers"]).Children.Select(c => c["name"].ToString()).ShouldBe(["api", "proxy"]);
        var container = pod["containers"][0];
        container["volumeMounts"][0]["mountPath"].ToString().ShouldBe("/tmp");
        container["envFrom"][0]["configMapRef"]["name"].ToString().ShouldBe("api-config", "the service still reads its configuration");
    }

    [Fact]
    public async Task TheEnvironment_ChangesAndRemoves_WhatTheAppHostSets()
    {
        var svc = await ServiceAsync(k8s =>
            {
                k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd", ["zone"] = "a" };
                k8s.Pod["priorityClassName"] = "high";
                k8s.Container["env"] = new JsonArray(new JsonObject { ["name"] = "MODE", ["value"] = "fast" });
            },
            """
            {
              "pod": { "nodeSelector": { "zone": "b" }, "priorityClassName": null },
              "container": { "env": [ { "name": "MODE", "valueFrom": { "fieldRef": { "fieldPath": "metadata.name" } } } ] }
            }
            """);

        var pod = Pod(svc);
        pod["nodeSelector"]["disk"].ToString().ShouldBe("ssd");
        pod["nodeSelector"]["zone"].ToString().ShouldBe("b");
        Text(pod, "priorityClassName").ShouldBeNull();
        var mode = ((YamlSequenceNode)pod["containers"][0]["env"]).Children.ShouldHaveSingleItem();
        Text(mode, "value").ShouldBeNull("a variable has a value or a source, not both");
        mode["valueFrom"]["fieldRef"]["fieldPath"].ToString().ShouldBe("metadata.name");
    }

    [Fact]
    public async Task AProbe_KeepsItsTiming_ButHasOneCheck()
    {
        var probe = Container(await ServiceAsync(environment:
            """{ "container": { "readinessProbe": { "exec": { "command": ["true"] } } } }"""))["readinessProbe"];

        Text(probe, "tcpSocket").ShouldBeNull();
        probe["exec"]["command"][0].ToString().ShouldBe("true");
        Text(probe, "periodSeconds").ShouldBe("10");
    }

    [Theory]
    [InlineData("""{ "deployment": { "spec": { "replicas": 3 } } }""", "serviceOverrides")]
    [InlineData("""{ "deployment": { "spec": { "selector": null } } }""", "find the pods")]
    [InlineData("""{ "deployment": { "metadata": { "name": "other" } } }""", "the service's name")]
    [InlineData("""{ "deployment": { "spec": null } }""", "can't do without")]
    [InlineData("""{ "container": { "image": "other" } }""", "image tag")]
    [InlineData("""{ "pod": { "containers": [ { "name": "api" } ] } }""", "sidecars")]
    [InlineData("""{ "pod": { "containers": null } }""", "sidecars")]
    [InlineData("""{ "pod": { "restartPolicy": "Never" } }""", "always restart")]
    [InlineData("""{ "podLabels": { "app": "other" } }""", "label 'app'")]
    [InlineData("""{ "podAnnotations": { "deployify/config-hash": "x" } }""", "annotation 'deployify/config-hash'")]
    [InlineData("""{ "cpuLimit": "fast" }""", "isn't a Kubernetes quantity")]
    [InlineData("""{ "memoryRequest": "2Gi", "memoryLimit": "1Gi" }""", "more than its limit")]
    public async Task WhatDeployifyNeeds_OrKubernetesRefuses_Stops(string environment, string why)
    {
        var message = (await Should.ThrowAsync<InvalidOperationException>(() => ServiceAsync(environment: environment))).Message;

        message.ShouldStartWith("The Kubernetes settings of 'api'");
        message.ShouldContain(why);
    }

    [Fact]
    public async Task AParameter_IsFilledIn_ASecretIsRefused_AndOtherBracesStay()
    {
        static void Parameter(AspireManifest manifest, bool secret)
            => manifest.Resources["pool"] = JsonSerializer.Deserialize<AspireResource>($$"""
                { "type": "parameter.v0", "value": "{pool.inputs.value}", "inputs": { "value": { "type": "string", "secret": {{(secret ? "true" : "false")}}, "default": { "value": "fast" } } } }
                """)!;
        static void Settings(KubernetesServiceSettings k8s)
        {
            k8s.Pod["nodeSelector"] = new JsonObject { ["pool"] = "{pool.value}" };
            k8s.PodAnnotations["example.com/json"] = """{"a":{"b":1}}""";
        }

        var svc = await ServiceAsync(Settings, change: m => Parameter(m, secret: false));

        Pod(svc)["nodeSelector"]["pool"].ToString().ShouldBe("fast");
        Deployment(svc)["spec"]["template"]["metadata"]["annotations"]["example.com/json"].ToString().ShouldBe("""{"a":{"b":1}}""");
        (await Should.ThrowAsync<InvalidOperationException>(() => ServiceAsync(Settings, change: m => Parameter(m, secret: true))))
            .Message.ShouldContain("hold the secret {pool.value}");
    }

    [Fact]
    public async Task ARunOnceJob_GetsThePodsSettings_WithoutProbes()
    {
        var svc = await ServiceAsync(k8s =>
        {
            k8s.MemoryLimit = "1Gi";
            k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd" };
            k8s.Container["livenessProbe"] = new JsonObject { ["tcpSocket"] = new JsonObject { ["port"] = 1 } };
            k8s.Deployment["spec"] = new JsonObject { ["minReadySeconds"] = 5 };
        });

        var spec = Parse(KubernetesManifestBuilder.ToText(KubernetesManifestBuilder.BuildJob(svc, "api-1", TimeSpan.FromMinutes(1))
            .Single(f => f.FileName == KubernetesManifestBuilder.JobFileName).Model))["spec"];

        Text(spec, "minReadySeconds").ShouldBeNull();
        var pod = spec["template"]["spec"];
        pod["nodeSelector"]["disk"].ToString().ShouldBe("ssd");
        pod["containers"][0]["resources"]["limits"]["memory"].ToString().ShouldBe("1Gi");
        Text(pod["containers"][0], "livenessProbe").ShouldBeNull();
        pod["restartPolicy"].ToString().ShouldBe("Never");
    }

    [Fact]
    public async Task ACanary_ReadsItsOwnConfiguration_InInitContainersToo()
    {
        var svc = await ServiceAsync(k8s => k8s.Pod["initContainers"] = new JsonArray(new JsonObject
        {
            ["name"] = "warm-up", ["image"] = "busybox:1",
            ["envFrom"] = new JsonArray(new JsonObject { ["configMapRef"] = new JsonObject { ["name"] = "api-config" } })
        }));
        var deployment = KubernetesManifestBuilder.ToText(KubernetesManifestBuilder.Build(svc).Single(f => f.FileName == "deployment.yaml").Model);

        var canary = Parse(CandidateManifests.Deployment(deployment, "api", "api-canary", preview: false, replicas: 1, "api-config-candidate", "api-config"));

        canary["spec"]["template"]["spec"]["initContainers"][0]["envFrom"][0]["configMapRef"]["name"].ToString().ShouldBe("api-config-candidate");
    }

    [Fact]
    public async Task AServiceThatIsntInTheAppHost_IsWarnedAbout()
    {
        using var loggers = new WarningLoggers();
        var config = new KubernetesTargetConfig { Services = new() { ["apo"] = new() } };

        await new KubernetesManifestGenerator(loggers.CreateLogger("test")).GenerateAsync(
            Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), config, TestContext.Current.CancellationToken);

        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("kubernetes.services lists 'apo'");
    }

    [Fact]
    public async Task AHelmChart_HasTheSettings_AndAllResourcesInItsValues()
    {
        var svc = await ServiceAsync(k8s =>
        {
            k8s.Container["resources"] = new JsonObject { ["limits"] = new JsonObject { ["nvidia.com/gpu"] = 1, ["cpu"] = null } };
            k8s.Pod["nodeSelector"] = new JsonObject { ["disk"] = "ssd" };
            k8s.PodAnnotations["example.com/template"] = "{{ .Name }}";
        });
        using var dir = new TempDir();

        await new HelmChartWriter().WriteChartAsync(svc, dir.Path, ct: TestContext.Current.CancellationToken);

        var chart = HelmChartWriter.ChartDirectory(dir.Path, "api");
        var resources = Parse(await File.ReadAllTextAsync(Path.Combine(chart, "values.yaml"), TestContext.Current.CancellationToken))["resources"];
        ((YamlMappingNode)resources["limits"]).Children.ToDictionary(c => c.Key.ToString(), c => c.Value.ToString())
            .ShouldBe(new Dictionary<string, string> { ["memory"] = "512Mi", ["nvidia.com/gpu"] = "1" });
        var template = await File.ReadAllTextAsync(Path.Combine(chart, "templates", "deployment.yaml"), TestContext.Current.CancellationToken);
        template.ShouldContain("disk: \"ssd\"");
        template.ShouldContain("toYaml .Values.resources");
        template.ShouldContain("""{{ "{{" }} .Name {{ "}}" }}""", customMessage: "Helm must print the braces");
    }

    [Fact]
    public async Task AHelmChart_WithoutAnyResources_IsStillValid()
    {
        var svc = await ServiceAsync(environment: """{ "container": { "resources": null } }""");
        using var dir = new TempDir();

        await new HelmChartWriter().WriteChartAsync(svc, dir.Path, ct: TestContext.Current.CancellationToken);

        (await File.ReadAllTextAsync(Path.Combine(HelmChartWriter.ChartDirectory(dir.Path, "api"), "values.yaml"), TestContext.Current.CancellationToken))
            .ShouldContain("resources: {}\n");
    }
}
