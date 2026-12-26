using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes.Manifests;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// The pods read the ConfigMap through envFrom, so a new value only reaches them in a new pod. The
/// ConfigMap's hash in the pod template makes a change to the values a change to the template.
/// </summary>
public sealed class KubernetesConfigHashTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<KubernetesServiceManifest> ServiceAsync(string name, Action<AspireManifest>? change = null)
    {
        var manifest = Fixtures.SimpleManifest();
        change?.Invoke(manifest);
        var config = Fixtures.KubernetesConfig();
        return (await new KubernetesManifestGenerator().GenerateAsync(manifest, config, KubernetesDeploymentTarget.GetConfig(config), Ct))
            .Single(s => s.ServiceName == name);
    }

    private static string DeploymentYaml(KubernetesServiceManifest svc)
        => KubernetesManifestBuilder.ToText(KubernetesManifestBuilder.Build(svc).Single(f => f.FileName == "deployment.yaml").Model)
            .ReplaceLineEndings("\n");

    [Fact]
    public async Task ThePodTemplate_CarriesTheConfigMapsHash()
    {
        var svc = await ServiceAsync("api");

        svc.HasConfigMap.ShouldBeTrue();
        svc.ConfigHash.ShouldNotBeNull().ShouldMatch("^[0-9a-f]{16}$");
        // Under template.metadata, where a change rolls the pods.
        DeploymentYaml(svc).ShouldContain($"""
                  annotations:
                    {KubernetesServiceManifest.ConfigHashAnnotation}: "{svc.ConfigHash}"
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task ANewValue_ChangesThePodTemplate()
    {
        var before = await ServiceAsync("api");
        var after = await ServiceAsync("api", m => m.Resources["api"].Env!["ASPNETCORE_ENVIRONMENT"] = "Staging");

        after.ConfigHash.ShouldNotBe(before.ConfigHash);
        DeploymentYaml(after).ShouldNotBe(DeploymentYaml(before));
    }

    [Fact]
    public async Task TheSameValues_GiveTheSameHash_WhateverTheirOrder()
    {
        var one = await ServiceAsync("api");
        one.Env = new Dictionary<string, string> { ["B"] = "2", ["A"] = "1" };
        var other = await ServiceAsync("api");
        other.Env = new Dictionary<string, string> { ["A"] = "1", ["B"] = "2" };

        other.ConfigHash.ShouldBe(one.ConfigHash);
        DeploymentYaml(other).ShouldBe(DeploymentYaml(one));
    }

    [Fact]
    public void KeysAndValues_CantRunTogether()
    {
        var a = new KubernetesServiceManifest { Env = new Dictionary<string, string> { ["A"] = "BC" } };
        var b = new KubernetesServiceManifest { Env = new Dictionary<string, string> { ["AB"] = "C" } };

        a.ConfigHash.ShouldNotBe(b.ConfigHash);
    }

    [Fact]
    public async Task OnlyTheConfigMap_IsHashed_NotTheSecretValues()
    {
        var config = SecretManifests.Config(Core.SecretBackends.SecretBackendType.Inline);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");
        svc.HasSecret.ShouldBeTrue();

        // A manifest with the same plain values and no secrets has the same hash.
        new KubernetesServiceManifest { Env = svc.Env }.ConfigHash.ShouldBe(svc.ConfigHash);
    }

    [Fact]
    public async Task WithoutAConfigMap_ThereIsNoHash()
    {
        var svc = await ServiceAsync("redis");

        svc.HasConfigMap.ShouldBeFalse();
        svc.ConfigHash.ShouldBeNull();
        DeploymentYaml(svc).ShouldNotContain(KubernetesServiceManifest.ConfigHashAnnotation);
    }

    [Fact]
    public async Task AJobRun_HasNoHash()
    {
        // Every run is a new Job, which starts with the current values anyway.
        var svc = await ServiceAsync("api");
        var job = KubernetesManifestBuilder.BuildJob(svc, "api-run", TimeSpan.FromMinutes(5))
            .Single(f => f.FileName == KubernetesManifestBuilder.JobFileName);

        KubernetesManifestBuilder.ToText(job.Model).ShouldNotContain(KubernetesServiceManifest.ConfigHashAnnotation);
    }
}
