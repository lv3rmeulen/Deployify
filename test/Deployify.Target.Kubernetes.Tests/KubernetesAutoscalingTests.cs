using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes.Manifests;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>A service whose number of pods follows its load: the autoscaler, and what Deployify leaves to it.</summary>
public sealed class KubernetesAutoscalingTests
{
    private const string TwoToTen = """{ "autoscaling": { "minReplicas": 2, "maxReplicas": 10, "cpuUtilization": 70 } }""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireManifest Manifest(KubernetesAutoscaling? appHost = null, int? replicas = null)
    {
        var manifest = Fixtures.SingleService("api").WithReplicas("api", replicas);
        if (appHost is not null)
        {
            // As AddDeployify writes them, and loading the manifest reads them.
            manifest.Resources["deployify"] = JsonSerializer.Deserialize<AspireResource>(new JsonObject
            {
                ["type"] = "deployify.v0",
                ["settings"] = new JsonObject
                {
                    [KubernetesServiceSettings.ManifestKey] = new JsonObject { ["api"] = new KubernetesServiceSettings { Autoscaling = appHost }.ToManifest() }
                }
            }.ToJsonString())!;
            manifest = manifest.WithTargetSettings();
            manifest.Resources.Remove("deployify");
        }

        return manifest;
    }

    private static EnvironmentConfig Config(string? environment = null, int? count = null)
    {
        var config = Fixtures.KubernetesConfig().WithCount("api", count);
        config.TargetConfig["kubernetes"] = JsonDocument.Parse(
            $$"""{ "namespacePrefix": "test" {{(environment is null ? "" : $", \"services\": {{ \"api\": {environment} }}")}} }""").RootElement;
        return config;
    }

    private static async Task<KubernetesServiceManifest> ServiceAsync(AspireManifest manifest, EnvironmentConfig config)
        => (await new KubernetesManifestGenerator().GenerateAsync(manifest, config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single();

    private static string? File(KubernetesServiceManifest svc, string name)
        => KubernetesManifestBuilder.Build(svc).Where(f => f.FileName == name).Select(f => KubernetesManifestBuilder.ToText(f.Model)).SingleOrDefault();

    // ── What is generated ─────────────────────────────────────────────────────

    [Fact]
    public async Task AnAutoscaledService_GetsAnAutoscaler_AndADeploymentWithoutReplicas()
    {
        var svc = await ServiceAsync(Manifest(), Config("""{ "autoscaling": { "minReplicas": 2, "maxReplicas": 10, "cpuUtilization": 70, "memoryUtilization": 85 } }"""));

        File(svc, "deployment.yaml")!.ShouldNotContain("replicas:");
        File(svc, "hpa.yaml")!.ReplaceLineEndings("\n").ShouldBe("""
            apiVersion: autoscaling/v2
            kind: HorizontalPodAutoscaler
            metadata:
              name: api
              namespace: test-api
              labels:
                app: api
                app.kubernetes.io/managed-by: deployify
            spec:
              scaleTargetRef:
                apiVersion: apps/v1
                kind: Deployment
                name: api
              minReplicas: 2
              maxReplicas: 10
              metrics:
                - type: Resource
                  resource:
                    name: cpu
                    target:
                      type: Utilization
                      averageUtilization: 70
                - type: Resource
                  resource:
                    name: memory
                    target:
                      type: Utilization
                      averageUtilization: 85

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task WithoutTheSetting_NothingChanges()
    {
        var svc = await ServiceAsync(Manifest(replicas: 3), Config());

        File(svc, "deployment.yaml")!.ShouldContain("replicas: 3");
        File(svc, "hpa.yaml").ShouldBeNull();
    }

    [Theory]
    [InlineData("""{ "autoscaling": { "maxReplicas": 5 } }""", 3, 3, 5)] // WithReplicas is the least
    [InlineData("""{ "autoscaling": { "maxReplicas": 2 } }""", 3, 2, 2)]
    [InlineData("""{ "autoscaling": { "maxReplicas": 5 } }""", null, 1, 5)] // the default is
    public async Task TheMinimum_DefaultsToTheServicesReplicas(string environment, int? replicas, int min, int max)
        => (await ServiceAsync(Manifest(replicas: replicas), Config(environment))).Autoscaler.ShouldBe(new KubernetesAutoscaler(min, max, 80, null));

    [Theory]
    [InlineData("""{ "autoscaling": { "maxReplicas": 20 } }""", 4, 20, 60)]
    [InlineData("""{ "autoscaling": { "maxReplicas": 2 } }""", 2, 2, 60)] // the AppHost's minimum follows
    [InlineData("""{ "autoscaling": { "minReplicas": 12 } }""", 12, 12, 60)] // and its maximum
    [InlineData("""{ "autoscaling": { "cpuUtilization": 50 } }""", 4, 8, 50)]
    public async Task TheEnvironment_ChangesWhatItSets(string environment, int min, int max, int cpu)
        => (await ServiceAsync(Manifest(new() { MinReplicas = 4, MaxReplicas = 8, CpuUtilization = 60 }), Config(environment)))
            .Autoscaler.ShouldBe(new KubernetesAutoscaler(min, max, cpu, null));

    [Fact]
    public async Task AnEnvironment_CanTurnItOff_OrFixTheNumberOfPods()
    {
        var manifest = Manifest(new() { MinReplicas = 2, MaxReplicas = 8 }, replicas: 3);

        var off = await ServiceAsync(manifest, Config("""{ "autoscaling": { "enabled": false } }"""));
        var counted = await ServiceAsync(manifest, Config(count: 1));

        (off.Autoscaler, off.Replicas).ShouldBe((null, 3));
        (counted.Autoscaler, counted.Replicas).ShouldBe((null, 1));
    }

    [Theory]
    [InlineData("""{ "autoscaling": { "minReplicas": 2 } }""", null, "maxReplicas")]
    [InlineData("""{ "autoscaling": { "minReplicas": 5, "maxReplicas": 2 } }""", null, "at least 5 pods, but at most 2")]
    [InlineData("""{ "autoscaling": { "minReplicas": 0, "maxReplicas": 2 } }""", null, "less than 1 pod")]
    [InlineData("""{ "autoscaling": { "maxReplicas": 2, "cpuUtilization": -1 } }""", null, "below 0 percent")]
    [InlineData("""{ "autoscaling": { "maxReplicas": 2, "cpuUtilization": 0 } }""", null, "neither")]
    [InlineData("""{ "cpuRequest": "", "autoscaling": { "maxReplicas": 2 } }""", null, "cpuRequest")]
    [InlineData("""{ "memoryRequest": "", "autoscaling": { "maxReplicas": 2, "memoryUtilization": 80 } }""", null, "memoryRequest")]
    [InlineData("""{ "autoscaling": { "maxReplicas": 2 } }""", 3, "a count of 3")]
    public async Task WhatCantWork_IsRefused(string environment, int? count, string expected)
        => (await Should.ThrowAsync<InvalidOperationException>(() => ServiceAsync(Manifest(), Config(environment, count)))).Message.ShouldContain(expected);

    [Fact]
    public async Task AServiceWithAWritableVolume_IsRefused()
    {
        var manifest = Manifest();
        manifest.Resources["api"].ExtensionData = new()
        {
            ["volumes"] = JsonDocument.Parse("""[{ "name": "data", "target": "/data", "readOnly": false }]""").RootElement
        };

        (await Should.ThrowAsync<InvalidOperationException>(() => ServiceAsync(manifest, Config(TwoToTen)))).Message.ShouldContain("volume (data)");
    }

    [Fact]
    public async Task NextToASidecar_OnlyTheServicesOwnContainerCounts()
    {
        var hpa = File(await ServiceAsync(Manifest(), Config(
            """{ "autoscaling": { "maxReplicas": 3 }, "pod": { "containers": [ { "name": "proxy", "image": "envoy:1" } ] } }""")), "hpa.yaml")!;

        hpa.ShouldContain("type: ContainerResource");
        hpa.ShouldContain("container: api");
    }

    [Fact]
    public async Task ARunOnceJob_GetsNoAutoscaler()
        => KubernetesManifestBuilder.BuildJob(await ServiceAsync(Manifest(), Config(TwoToTen)), "api-1", TimeSpan.FromMinutes(1))
            .ShouldNotContain(f => f.FileName == "hpa.yaml");

    // ── Applying ──────────────────────────────────────────────────────────────

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static string Live(int replicas, long generation = 8, string image = "api:1", int? applied = null)
    {
        var annotations = new JsonObject { ["deployment.kubernetes.io/revision"] = "3" };
        if (applied is not null)
        {
            annotations["kubectl.kubernetes.io/last-applied-configuration"] =
                new JsonObject { ["spec"] = new JsonObject { ["replicas"] = applied, ["paused"] = false } }.ToJsonString();
        }

        return new JsonObject
        {
            ["metadata"] = new JsonObject { ["name"] = "api", ["generation"] = generation, ["annotations"] = annotations },
            ["spec"] = new JsonObject { ["replicas"] = replicas, ["template"] = new JsonObject { ["image"] = image } },
            ["status"] = new JsonObject
            {
                ["observedGeneration"] = generation, ["replicas"] = replicas, ["updatedReplicas"] = replicas, ["availableReplicas"] = replicas
            }
        }.ToJsonString();
    }

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

    private static async Task<(AppliedRevision Applied, FakeProcessRunner Fake)> ApplyAsync(string live, string? environment = TwoToTen)
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(live));
        var target = Target(fake);
        var config = Config(environment);
        await target.GenerateAsync(Manifest(), config, dir.Path, Ct);
        return (await target.ApplyServiceAsync(Manifest(), config, dir.Path, "api", Ct), fake);
    }

    [Fact]
    public async Task TheFirstApply_MakesKubectlForgetTheReplicasItSet_SoThePodsStay()
    {
        var (applied, fake) = await ApplyAsync(Live(5, applied: 5));

        applied.Success.ShouldBeTrue();
        var annotate = fake.Single("annotate", "deployment/api").Args;
        annotate.ShouldContain("""kubectl.kubernetes.io/last-applied-configuration={"spec":{"paused":false}}""");
        fake.Calls.FindIndex(c => c.Args.Contains("annotate")).ShouldBeLessThan(
            fake.Calls.FindIndex(c => c.Args.Contains("apply") && c.Args.Any(a => a.EndsWith("deployment.yaml") || a.EndsWith("api"))));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("scale"));
    }

    [Fact]
    public async Task LaterApplies_LeaveThePodsToTheAutoscaler()
    {
        var (_, fake) = await ApplyAsync(Live(7));

        fake.Calls.ShouldNotContain(c => c.Args.Contains("scale") || c.Args.Contains("annotate"));
    }

    [Theory]
    [InlineData(1)] // new: a Deployment without replicas starts with one
    [InlineData(0)] // stopped, or rolled back when it was new: the autoscaler wouldn't start it
    public async Task AnApply_RunsAtLeastTheMinimum(int live)
    {
        var (_, fake) = await ApplyAsync(Live(live));

        fake.Single("scale", "deployment/api").Args.ShouldContain("--replicas=2");
    }

    [Fact]
    public async Task AFixedNumberOfPods_IsLeftToTheDeployment()
    {
        var (applied, fake) = await ApplyAsync(Live(0, applied: 1), environment: null);

        applied.Revision.ShouldBe("8");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("scale") || c.Args.Contains("annotate"));
    }

    // ── Health gate and rollback ──────────────────────────────────────────────

    [Fact]
    public async Task ScalingDuringARollout_DoesntFailIt_ButAnotherVersionDoes()
    {
        var (applied, _) = await ApplyAsync(Live(2));

        var scaled = KubernetesRolloutHealth.Evaluate(KubernetesDeploymentStatus.Parse(Live(4, generation: 10)), applied.Revision!);
        var replaced = KubernetesRolloutHealth.Evaluate(KubernetesDeploymentStatus.Parse(Live(4, generation: 10, image: "api:2")), applied.Revision!);

        (scaled.State, scaled.Detail).ShouldBe((HealthState.Healthy, "4/4 pod(s) available"));
        (replaced.State, replaced.Detail!).ShouldBe((HealthState.Failed, "the deployment was changed again (generation 10)"));
    }

    [Theory]
    [InlineData(8, false)] // the autoscaler added pods for the load
    [InlineData(1, true)]
    public async Task ARollback_KeepsThePodsTheLoadNeeds(int now, bool scales)
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Live(4, generation: 7)));
        var target = Target(fake);
        var config = Config(TwoToTen);
        var snapshot = await target.CaptureAsync(Manifest(), config, "api", Ct);
        fake.When(["get", "deployment", "api"], Ok(Live(now, generation: 9)));

        var revision = await target.RestoreAsync(config, snapshot, Ct);

        fake.Calls.Any(c => c.Args.Contains("scale") && c.Args.Contains("--replicas=4")).ShouldBe(scales);
        revision!.ShouldStartWith("9@");
    }

    [Fact]
    public async Task AtABlueGreenPromotion_TheServiceGetsAsManyPodsAsThePreview()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "deployment", "api"], Ok(Live(2)))
            .When(["get", "deployment", "api-preview"], Ok(Live(6)));
        var target = Target(fake);
        await target.GenerateAsync(Manifest(), Config(TwoToTen), dir.Path, Ct);

        await target.PromoteAsync(Manifest(), Config(TwoToTen), dir.Path, "api", "api-preview", Ct);

        fake.Single("scale", "deployment/api").Args.ShouldContain("--replicas=6");
    }

    // ── Comparing and cleaning up ─────────────────────────────────────────────

    private static FakeProcessRunner Cluster(int replicas) => new FakeProcessRunner()
        .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"], Ok(KubernetesNamespaceList.Of("test", ["test-api"])))
        .When(["get", "deployment", "api"], Ok(Live(replicas)));

    private static async Task<DiffEntry> DiffAsync(FakeProcessRunner fake, string? environment)
    {
        using var dir = new TempDir();
        return (await Target(fake).DiffAsync(Manifest(), Config(environment), dir.Path, Ct)).Single();
    }

    [Theory]
    [InlineData(7, DiffKind.Unchanged)]
    [InlineData(0, DiffKind.Changed)]
    public async Task APlan_LeavesTheNumberOfPodsOut_UnlessTheServiceIsStopped(int replicas, DiffKind expected)
        => (await DiffAsync(Cluster(replicas), TwoToTen)).Kind.ShouldBe(expected);

    [Fact]
    public async Task TurningItOff_RemovesTheAutoscaler()
    {
        var fake = Cluster(2).When(["get", "horizontalpodautoscalers"], Ok(
            """{"items":[{"kind":"HorizontalPodAutoscaler","metadata":{"name":"api","labels":{"app":"api"}}}]}"""));

        (await DiffAsync(fake, null)).NewValue!.ShouldContain("- HorizontalPodAutoscaler api");

        using var dir = new TempDir();
        await Target(fake).GenerateAsync(Manifest(), Config(), dir.Path, Ct);
        await Target(fake).ApplyAsync(Manifest(), Config(), dir.Path, Ct);
        fake.Single("delete", "horizontalpodautoscaler", "api");
    }

    [Fact]
    public async Task AnAccountWithoutRightsToAutoscalers_DeploysAsBefore()
    {
        var fake = Cluster(1).When(["get", "horizontalpodautoscalers"], new ProcessResult(1, "", "Error from server (Forbidden)"));

        (await DiffAsync(fake, null)).Kind.ShouldBe(DiffKind.Unchanged);
    }
}
