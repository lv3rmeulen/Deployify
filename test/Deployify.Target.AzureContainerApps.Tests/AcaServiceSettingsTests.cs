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
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>One service's own settings: from the AppHost (through the manifest), and from <c>aca.services</c> over them.</summary>
public sealed class AcaServiceSettingsTests : IDisposable
{
    private readonly AcaFixtures.TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static AspireManifest Manifest(Action<AcaServiceSettings>? appHost = null, bool endpoint = true)
    {
        var manifest = AcaFixtures.SingleService("api");
        var api = manifest.Resources["api"];
        api.Env = new() { ["GREETING"] = "hi" };
        if (!endpoint)
        {
            api.Bindings = null;
        }

        if (appHost is not null)
        {
            var settings = new AcaServiceSettings();
            appHost(settings);
            // As AddDeployify writes them, and loading the manifest reads them.
            manifest.Resources["deployify"] = JsonSerializer.Deserialize<AspireResource>(new JsonObject
            {
                ["type"] = "deployify.v0",
                ["settings"] = new JsonObject { [AcaServiceSettings.ManifestKey] = new JsonObject { ["api"] = settings.ToManifest() } }
            }.ToJsonString())!;
            manifest = manifest.WithTargetSettings();
            manifest.Resources.Remove("deployify");
        }

        return manifest;
    }

    private static EnvironmentConfig Config(string? services = null, string extra = "")
    {
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = JsonDocument.Parse($$"""
            { "subscriptionId": "s", "resourceGroup": "test-rg", "environmentName": "test-env" {{extra}} {{(services is null ? "" : $", \"services\": {services}")}} }
            """).RootElement;
        return config;
    }

    private static AcaDeploymentTarget Target()
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance)
        {
            Runner = new FakeProcessRunner().When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
        };

    private async Task<JsonElement> SpecAsync(AspireManifest manifest, EnvironmentConfig? config = null)
    {
        await Target().PlanAsync(manifest, config ?? Config(), _dir.Path, Ct);
        return JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(_dir.Path, "api.containerapp.json"), Ct)).RootElement;
    }

    private static JsonElement Template(JsonElement spec) => spec.GetProperty("properties").GetProperty("template");

    private static JsonElement Configuration(JsonElement spec) => spec.GetProperty("properties").GetProperty("configuration");

    private static (double Cpu, string Memory, int Min, int Max) Size(JsonElement spec)
    {
        var resources = Template(spec).GetProperty("containers")[0].GetProperty("resources");
        var scale = Template(spec).GetProperty("scale");
        return (resources.GetProperty("cpu").GetDouble(), resources.GetProperty("memory").GetString()!,
            scale.GetProperty("minReplicas").GetInt32(), scale.GetProperty("maxReplicas").GetInt32());
    }

    private async Task<string> ProblemAsync(AspireManifest manifest, EnvironmentConfig? config = null)
    {
        var message = (await Should.ThrowAsync<InvalidOperationException>(() => SpecAsync(manifest, config))).Message;
        (await Target().ValidateAsync(manifest, config ?? Config(), _dir.Path, Ct)).SelectMany(r => r.Errors).ShouldContain(message);
        return message;
    }

    // ── sizes ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithoutSettings_TheDefaultsApply()
        => Size(await SpecAsync(Manifest())).ShouldBe((0.25, "0.5Gi", 0, 3));

    [Fact]
    public async Task TheAppHost_SetsCpuMemoryAndReplicas()
        => Size(await SpecAsync(Manifest(a =>
        {
            a.Cpu = 1;
            a.Memory = "3Gi";
            a.MinReplicas = 2;
            a.MaxReplicas = 8;
        }))).ShouldBe((1, "3Gi", 2, 8));

    [Fact]
    public async Task OneOfCpuAndMemory_BringsTheOther()
    {
        Size(await SpecAsync(Manifest(a => a.Cpu = 0.75))).ShouldBe((0.75, "1.5Gi", 0, 3));
        Size(await SpecAsync(Manifest(a => a.Memory = "4Gi"))).ShouldBe((2, "4Gi", 0, 3));
    }

    [Fact]
    public async Task TheEnvironment_WinsOverTheAppHost()
    {
        var manifest = Manifest(a =>
        {
            a.Cpu = 2;
            a.MinReplicas = 3;
            a.MaxReplicas = 10;
        });

        // The memory follows the environment's CPU, not the AppHost's.
        Size(await SpecAsync(manifest, Config("""{ "api": { "cpu": 0.5, "minReplicas": 1 } }"""))).ShouldBe((0.5, "1Gi", 1, 10));
    }

    [Fact]
    public async Task TheReplicaOverride_WinsOverTheAppHost()
    {
        var config = Config();
        config.ServiceOverrides["api"] = new ServiceOverride { Count = 2 };

        Size(await SpecAsync(Manifest(a =>
        {
            a.MinReplicas = 4;
            a.MaxReplicas = 10;
        }), config)).ShouldBe((0.25, "0.5Gi", 2, 2));
    }

    [Fact]
    public async Task SizesSetByTheirAzureNames_CountToo()
        => Size(await SpecAsync(Manifest(a =>
        {
            a.Scale["minReplicas"] = 1;
            a.Scale["maxReplicas"] = 5;
            a.Container["resources"] = new JsonObject { ["cpu"] = 0.5 };
        }))).ShouldBe((0.5, "1Gi", 1, 5));

    // ── any property ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AnyProperty_IsLaidOverTheGeneratedSpec()
    {
        var spec = await SpecAsync(Manifest(a =>
        {
            a.Container["probes"] = new JsonArray(new JsonObject { ["type"] = "Liveness" });
            a.Ingress["customDomains"] = new JsonArray(new JsonObject { ["name"] = "shop.example.com" });
            a.Properties["workloadProfileName"] = "D4";
            a.Resource["tags"] = new JsonObject { ["team"] = "shop" };
        }));

        Template(spec).GetProperty("containers")[0].GetProperty("probes")[0].GetProperty("type").GetString().ShouldBe("Liveness");
        Template(spec).GetProperty("containers")[0].GetProperty("image").GetString().ShouldNotBeNull();
        Configuration(spec).GetProperty("ingress").GetProperty("customDomains")[0].GetProperty("name").GetString().ShouldBe("shop.example.com");
        Configuration(spec).GetProperty("ingress").GetProperty("targetPort").GetInt32().ShouldBe(8080);
        spec.GetProperty("properties").GetProperty("workloadProfileName").GetString().ShouldBe("D4");
        spec.GetProperty("tags").GetProperty("team").GetString().ShouldBe("shop");
    }

    [Fact]
    public async Task ListsWithNames_KeepWhatDeployifyGenerated()
    {
        var spec = await SpecAsync(Manifest(a =>
        {
            a.Container["env"] = new JsonArray(
                new JsonObject { ["name"] = "GREETING", ["value"] = "hello" }, new JsonObject { ["name"] = "MORE", ["value"] = "1" });
            a.Template["containers"] = new JsonArray(new JsonObject { ["name"] = "proxy", ["image"] = "envoy:1" });
        }));

        var containers = Template(spec).GetProperty("containers");
        containers.EnumerateArray().Select(c => c.GetProperty("name").GetString()).ShouldBe(["api", "proxy"]);
        containers[0].GetProperty("env").EnumerateArray().Select(e => $"{e.GetProperty("name")}={e.GetProperty("value")}")
            .ShouldBe(["GREETING=hello", "MORE=1"]);
    }

    [Fact]
    public async Task Null_RemovesAProperty_AlsoFromTheEnvironment()
        => Configuration(await SpecAsync(Manifest(), Config("""{ "api": { "resource": { "properties": { "configuration": { "ingress": { "allowInsecure": null } } } } } }""")))
            .GetProperty("ingress").TryGetProperty("allowInsecure", out _).ShouldBeFalse();

    [Fact]
    public async Task LookingAtAPlace_AddsNothing()
        => Configuration(await SpecAsync(Manifest(a => _ = a.Ingress.Count + a.Scale.Count, endpoint: false))).TryGetProperty("ingress", out _).ShouldBeFalse();

    [Fact]
    public async Task AWorkerWithAScaleRule_MayScaleToZero()
    {
        Size(await SpecAsync(Manifest(endpoint: false))).Min.ShouldBe(1);
        Size(await SpecAsync(Manifest(a => a.Scale["rules"] = new JsonArray(new JsonObject { ["name"] = "queue" }), endpoint: false))).Min.ShouldBe(0);
    }

    [Fact]
    public async Task Parameters_AreResolved_ButASecretIsRefused()
    {
        AspireManifest With(bool secret)
        {
            var manifest = Manifest(a => a.Ingress["customDomains"] = new JsonArray(new JsonObject { ["name"] = "{domain.value}" }));
            manifest.Resources["domain"] = JsonSerializer.Deserialize<AspireResource>(
                $$"""{ "type": "parameter.v0", "value": "{domain.inputs.value}", "inputs": { "value": { "type": "string", "secret": {{(secret ? "true" : "false")}} } } }""")!;
            return manifest;
        }

        var config = Config();
        config.Parameters["domain"] = "shop.example.com";

        Configuration(await SpecAsync(With(false), config)).GetProperty("ingress").GetProperty("customDomains")[0]
            .GetProperty("name").GetString().ShouldBe("shop.example.com");
        (await ProblemAsync(With(true), config)).ShouldContain("hold the secret");
    }

    [Fact]
    public async Task IngressTypeNone_StillMeansNoIngress()
        => Configuration(await SpecAsync(Manifest(a => a.Ingress["stickySessions"] = new JsonObject { ["affinity"] = "sticky" }),
            Config(extra: ", \"ingressType\": \"None\""))).TryGetProperty("ingress", out _).ShouldBeFalse();

    [Fact]
    public async Task ARunOnceJob_GetsWhatAJobCanHave()
    {
        var config = Config();
        var cfg = new AcaTargetConfig { SubscriptionId = "s" };
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(Manifest(a =>
        {
            a.Cpu = 2;
            a.Properties["workloadProfileName"] = "D4";
            a.Ingress["stickySessions"] = new JsonObject { ["affinity"] = "sticky" };
        }), config, cfg, Ct)).Single();

        var job = JsonDocument.Parse(await File.ReadAllTextAsync(
            await generator.WriteJobSpecAsync(app, config, cfg, _dir.Path, TimeSpan.FromMinutes(5), Ct), Ct)).RootElement;

        Template(job).GetProperty("containers")[0].GetProperty("resources").GetProperty("memory").GetString().ShouldBe("4Gi");
        job.GetProperty("properties").GetProperty("workloadProfileName").GetString().ShouldBe("D4");
        Configuration(job).TryGetProperty("ingress", out _).ShouldBeFalse();
        Template(job).TryGetProperty("scale", out _).ShouldBeFalse();
    }

    // ── refused ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WhatDeployifyManages_CantBeSet()
    {
        (await ProblemAsync(Manifest(a => a.Container["image"] = "other"))).ShouldContain("name or image");
        (await ProblemAsync(Manifest(a => a.Resource["name"] = "other"))).ShouldContain("aca.appPrefix");
        (await ProblemAsync(Manifest(a => a.Ingress["traffic"] = new JsonArray()))).ShouldContain("Rollouts");
        (await ProblemAsync(Manifest(a => a.Configuration["activeRevisionsMode"] = "Multiple"))).ShouldContain("rollout strategy");
        (await ProblemAsync(Manifest(a => a.Template["containers"] = new JsonArray(new JsonObject { ["name"] = "api" })))).ShouldContain("sidecars");
        (await ProblemAsync(Manifest(a => a.Ingress["external"] = true, endpoint: false))).ShouldContain("no endpoint");
    }

    [Fact]
    public async Task ValuesThatCantWork_StopPlan()
    {
        (await ProblemAsync(Manifest(a => a.Cpu = 0))).ShouldContain("more than 0");
        (await ProblemAsync(Manifest(a => a.Memory = "512Mi"))).ShouldContain("in Gi");
        (await ProblemAsync(Manifest(), Config("""{ "api": { "minReplicas": 5, "maxReplicas": 2 } }"""))).ShouldContain("at most 2");
    }
}
