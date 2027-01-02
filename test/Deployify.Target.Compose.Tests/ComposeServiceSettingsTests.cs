using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Compose.Tests;

/// <summary>A service's own Compose fields, from the AppHost and from <c>compose.services</c> (#54).</summary>
public sealed class ComposeServiceSettingsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static AspireManifest Manifest(Action<ComposeServiceSettings>? appHost = null)
    {
        var settings = new ComposeServiceSettings();
        appHost?.Invoke(settings);
        return new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["token"] = JsonSerializer.Deserialize<AspireResource>(
                    """{ "type": "parameter.v0", "value": "{token.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } }""")!,
                ["web"] = new()
                {
                    Type = "container.v1",
                    Image = "nginx:1",
                    Annotations = appHost is null ? null
                        : new() { [TargetSettings.Annotation(ComposeServiceSettings.ManifestKey)] = settings.ToManifest().ToJsonString() }
                },
                ["other"] = new() { Type = "container.v1", Image = "nginx:1" }
            }
        };
    }

    private async Task<YamlMappingNode> WriteAsync(
        AspireManifest manifest, ComposeServiceSettings? environment = null, bool job = false, ILogger? logger = null)
    {
        var config = Fixtures.ComposeConfig();
        config.Parameters["token"] = "S3cret";
        var cfg = new ComposeTargetConfig { ProjectName = "shop", GenerateProfiles = false };
        if (environment is not null)
        {
            cfg.Services = new() { ["web"] = environment };
        }

        var generator = new ComposeFileGenerator(logger);
        var services = await generator.GenerateAsync(manifest, config, cfg, Ct);
        services.Single(s => s.Name == "web").IsJob = job;
        var stream = new YamlStream();
        stream.Load(new StringReader(await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct), Ct)));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlMappingNode Web(YamlMappingNode root) => (YamlMappingNode)root["services"]["web"];

    private static string[] Keys(YamlNode node) => [.. ((YamlMappingNode)node).Children.Keys.Select(k => k.ToString())];

    private static string[] Items(YamlNode node) => [.. ((YamlSequenceNode)node).Children.Select(k => k.ToString())];

    [Fact]
    public async Task Settings_BecomeFieldsOfTheService()
    {
        var root = await WriteAsync(Manifest(s =>
        {
            s.Cpus = "0.5";
            s.Memory = "512m";
            s.User = "1000";
            s.PullPolicy = "always";
            s.Labels["traefik.http.routers.web.rule"] = "Host(`shop.example.com`)";
            s.Service["cap_drop"] = new JsonArray("ALL");
            s.Service["logging"] = new JsonObject { ["driver"] = "json-file", ["options"] = new JsonObject { ["max-size"] = "10m" } };
            s.Service["init"] = true;
        }));

        var web = Web(root);
        (web["cpus"].ToString(), web["mem_limit"].ToString(), web["user"].ToString(), web["pull_policy"].ToString())
            .ShouldBe(("0.5", "512m", "1000", "always"));
        web["labels"]["traefik.http.routers.web.rule"].ToString().ShouldBe("Host(`shop.example.com`)");
        Items(web["cap_drop"]).ShouldBe(["ALL"]);
        web["logging"]["options"]["max-size"].ToString().ShouldBe("10m");
        web["init"].ToString().ShouldBe("true");
        web["image"].ToString().ShouldBe("nginx:1");
        Keys(root["services"]["other"]).ShouldNotContain("labels");
    }

    [Fact]
    public async Task TheEnvironment_WinsOverTheAppHost_AndNullRemoves()
    {
        var web = Web(await WriteAsync(
            Manifest(s =>
            {
                s.Memory = "512m";
                s.Labels["a"] = "app";
                s.Labels["b"] = "app";
                s.Service["init"] = true;
            }),
            new ComposeServiceSettings { Memory = "2g", Labels = { ["a"] = "env" }, Service = new JsonObject { ["init"] = null, ["restart"] = "always" } }));

        web["mem_limit"].ToString().ShouldBe("2g");
        web["restart"].ToString().ShouldBe("always");
        (web["labels"]["a"].ToString(), web["labels"]["b"].ToString()).ShouldBe(("env", "app"));
        Keys(web).ShouldNotContain("init");
    }

    [Fact]
    public void SettingsInTheStateFile_AreRead()
    {
        var cfg = JsonSerializer.Deserialize<ComposeTargetConfig>(
            """{ "services": { "web": { "memory": "1g", "labels": { "a": "b" }, "service": { "cap_add": ["NET_ADMIN"] } } } }""",
            TargetConfigJsonOptions.Default)!;

        var web = cfg.Services!["web"].ToFields("web");
        web.ToJsonString().ShouldBe("""{"cap_add":["NET_ADMIN"],"mem_limit":"1g","labels":{"a":"b"}}""");
    }

    /// <summary>A reverse proxy in another project: its network exists, and the project's own stays.</summary>
    [Fact]
    public async Task ANetwork_IsAddedToTheProjects_AsAnExternalOne()
    {
        var root = await WriteAsync(Manifest(s => s.Service["networks"] = new JsonArray("proxy")));

        Items(Web(root)["networks"]).ShouldBe(["shop", "proxy"]);
        Items(root["services"]["other"]["networks"]).ShouldBe(["shop"]);
        Keys(root["networks"]).ShouldBe(["shop", "proxy"]);
        root["networks"]["proxy"]["external"].ToString().ShouldBe("true");
    }

    [Fact]
    public async Task ANetworkWithSettings_KeepsTheProjects()
    {
        var root = await WriteAsync(
            Manifest(s => s.Service["networks"] = new JsonObject { ["proxy"] = new JsonObject { ["aliases"] = new JsonArray("www") }, ["plain"] = null }),
            new ComposeServiceSettings { Service = new JsonObject { ["networks"] = new JsonArray("more") } });

        Keys(Web(root)["networks"]).ShouldBe(["shop", "proxy", "plain", "more"]);
        Items(Web(root)["networks"]["proxy"]["aliases"]).ShouldBe(["www"]);
        Keys(root["networks"]).ShouldBe(["shop", "more", "plain", "proxy"]);
    }

    [Fact]
    public async Task ASecret_IsAReference_AndADollarIsEscaped()
    {
        var root = await WriteAsync(Manifest(s =>
        {
            s.Labels["token"] = "t={token.value}";
            s.Labels["price"] = "$5 ${X}";
        }));

        Web(root)["labels"]["token"].ToString().ShouldBe("t=${Parameters__token}");
        Web(root)["labels"]["price"].ToString().ShouldBe("$$5 $${X}");
        (await File.ReadAllTextAsync(Path.Combine(_dir.Path, ".env"), Ct)).ShouldContain("Parameters__token='S3cret'");
    }

    [Theory]
    [InlineData("image")]
    [InlineData("container_name")]
    [InlineData("ports")]
    [InlineData("volumes")]
    [InlineData("environment")]
    [InlineData("depends_on")]
    [InlineData("network_mode")]
    public async Task AFieldDeployifyManages_StopsTheRun(string field)
        => (await Should.ThrowAsync<InvalidOperationException>(() => WriteAsync(Manifest(s => s.Service[field] = "x"))))
            .Message.ShouldStartWith($"The Compose settings of 'web' set '{field}'. ");

    [Fact]
    public async Task ComposesOwnLabels_AndReplicas_StopTheRun()
    {
        (await Should.ThrowAsync<InvalidOperationException>(() => WriteAsync(Manifest(s => s.Labels["com.docker.compose.service"] = "x"))))
            .Message.ShouldContain("com.docker.compose.service");
        (await Should.ThrowAsync<InvalidOperationException>(
                () => WriteAsync(Manifest(s => s.Service["deploy"] = new JsonObject { ["replicas"] = 2 }))))
            .Message.ShouldContain("WithReplicas");
    }

    [Fact]
    public async Task ARunOnceJob_DoesntRestart_WhateverTheSettingsSay()
    {
        var web = Web(await WriteAsync(
            Manifest(s => s.Service = new JsonObject { ["restart"] = "always", ["healthcheck"] = new JsonObject { ["test"] = "true" }, ["init"] = true }),
            job: true));

        web["restart"].ToString().ShouldNotBe("always");
        Keys(web).ShouldNotContain("healthcheck");
        Keys(web).ShouldContain("init");
    }

    [Fact]
    public async Task AspiresOwnCustomization_AndAnUnknownService_GiveAWarning()
    {
        using var loggers = new WarningLoggers();
        var manifest = Manifest();
        manifest.Resources["web"].Annotations = new() { [TargetSettings.Annotation(AspireCustomizations.ManifestKey)] = """["PublishAsDockerComposeService"]""" };
        await WriteAsync(manifest, logger: loggers.CreateLogger("compose"));
        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("WithDeployifyCompose");

        var cfg = new ComposeTargetConfig { Services = new() { ["wbe"] = new() } };
        await new ComposeFileGenerator(loggers.CreateLogger("compose")).GenerateAsync(Manifest(), Fixtures.ComposeConfig(), cfg, Ct);
        loggers.Warnings[^1].ShouldContain("'wbe'");
    }
}
