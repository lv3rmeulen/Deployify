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
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>Container Apps keeps the data protection keys of .NET projects, so that all their replicas have the same.</summary>
public sealed class AcaDataProtectionTests : IDisposable
{
    private readonly AcaFixtures.TempDir _dir = new();
    private readonly WarningLoggers _loggers = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _dir.Dispose();
        _loggers.Dispose();
    }

    /// <summary>An Azure that has the setting in its preview API only, and takes a while to change it.</summary>
    private sealed class Azure
    {
        public FakeProcessRunner Runner { get; }

        public bool? Enabled { get; set; }

        public int Busy { get; set; }

        public bool Ignores { get; set; }

        public List<string> Bodies { get; } = [];

        public List<string> Steps { get; } = [];

        public Azure()
        {
            Runner = new FakeProcessRunner()
                .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
                .When(s => s.Args is ["containerapp", "create", ..], _ => Step("deploy", """{"id":"/x"}"""))
                .When(s => s.Args is ["containerapp", "revision", "restart", ..], s => Step($"restart {After(s, "--revision")}"))
                .When(s => s.Args is ["rest", "--method", "get", ..], _ => new ProcessResult(0, new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["provisioningState"] = Busy-- > 0 ? "InProgress" : "Succeeded", ["latestRevisionName"] = "api--1",
                        ["configuration"] = new JsonObject
                        {
                            ["runtime"] = Enabled is { } on ? new JsonObject { ["dotnet"] = new JsonObject { ["autoConfigureDataProtection"] = on } } : null
                        }
                    }
                }.ToJsonString(), ""))
                .When(s => s.Args is ["rest", "--method", "patch", ..], s =>
                {
                    var body = File.ReadAllText(After(s, "--body")[1..]);
                    Bodies.Add(body);
                    if (!Ignores)
                    {
                        Enabled = JsonNode.Parse(body)!["properties"]!["configuration"]!["runtime"]!["dotnet"]!["autoConfigureDataProtection"]!.GetValue<bool>();
                        Busy = 2;
                    }

                    return Step("set");
                });
        }

        private ProcessResult Step(string step, string output = "")
        {
            Steps.Add(step);
            return new ProcessResult(0, output, "");
        }

        public static string After(ProcessSpec s, string option) => s.Args[s.Args.ToList().IndexOf(option) + 1];
    }

    private async Task ApplyAsync(FakeProcessRunner runner, AspireManifest? manifest = null, EnvironmentConfig? config = null)
    {
        manifest ??= AcaFixtures.SingleService("api");
        config ??= AcaFixtures.AcaConfig();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), _loggers.CreateLogger<AcaDeploymentTarget>())
        {
            Runner = runner, DataProtectionPollDelay = (_, _) => Task.CompletedTask
        };
        await target.GenerateAsync(manifest, config, _dir.Path, Ct);
        (await target.ApplyAsync(manifest, config, _dir.Path, Ct)).ShouldAllBe(r => r.Success);
    }

    private static EnvironmentConfig Config(string runtime)
    {
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = JsonDocument.Parse($$"""
            { "subscriptionId": "sub", "resourceGroup": "rg", "appPrefix": "pr-42", "services": { "api": { "resource": { "properties": { "configuration": { "runtime": {{runtime}} } } } } } }
            """).RootElement;
        return config;
    }

    [Fact]
    public async Task AProject_GetsIt_AfterItsDeploy_AndRestartsOnce()
    {
        var azure = new Azure();

        await ApplyAsync(azure.Runner);

        azure.Steps.ShouldBe(["deploy", "set", "restart api--1"]);
        azure.Bodies.ShouldHaveSingleItem().ShouldBe("""{"properties":{"configuration":{"runtime":{"dotnet":{"autoConfigureDataProtection":true}}}}}""");
        var rest = azure.Runner.Calls.Where(c => c.Args[0] == "rest").ToList();
        rest.ShouldAllBe(c => Azure.After(c, "--url") ==
            "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/test-rg/providers/Microsoft.App/containerApps/api");
        rest.ShouldAllBe(c => !c.Args.Any(a => a.Contains('&')));
        File.Exists(Azure.After(rest.Single(c => c.Args.Contains("patch")), "--body")[1..]).ShouldBeFalse();

        azure.Steps.Clear();
        await ApplyAsync(azure.Runner);
        azure.Steps.ShouldBe(["deploy"]);
        _loggers.Warnings.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, "set")]
    [InlineData(null, "")] // off is what Azure does by itself
    public async Task TheServicesSettings_TurnItOff(bool? before, string expected)
    {
        var azure = new Azure { Enabled = before };

        await ApplyAsync(azure.Runner, config: Config("""{ "dotnet": { "autoConfigureDataProtection": false } }"""));

        azure.Steps.Contains("set").ShouldBe(expected == "set");
        azure.Enabled.GetValueOrDefault().ShouldBeFalse();
    }

    [Fact]
    public async Task AContainer_OrAProjectWithoutIt_IsLeftAlone()
    {
        var azure = new Azure();

        await ApplyAsync(azure.Runner, AcaFixtures.SingleService("api", "container.v0"));
        await ApplyAsync(azure.Runner, config: Config("null"));

        azure.Runner.Calls.ShouldNotContain(c => c.Args[0] == "rest");
    }

    [Fact]
    public async Task WhenAzureDoesntTakeIt_TheAppIsDeployed_WithAWarning()
    {
        var ignoring = new Azure { Ignores = true };
        await ApplyAsync(ignoring.Runner);
        ignoring.Steps.ShouldBe(["deploy", "set"], "nothing changed, so there is nothing to restart for");
        _loggers.Warnings.ShouldHaveSingleItem().ShouldContain("Azure didn't take over the setting");

        var refusing = new Azure();
        refusing.Runner.When(["rest", "--method", "patch"], new ProcessResult(1, "", "Forbidden: disallowed by policy"));
        await ApplyAsync(refusing.Runner);
        _loggers.Warnings[1].ShouldContain("disallowed by policy");
    }

    [Fact]
    public async Task TheSpecShowsIt_ForProjectsOnly_AndNotForJobs()
    {
        var config = AcaFixtures.AcaConfig();
        async Task<AcaApp> App(string type) => (await new AcaManifestGenerator().GenerateAsync(AcaFixtures.SingleService("api", type), config, new AcaTargetConfig(), Ct)).Single();
        async Task<JsonNode?> Runtime(string type) => JsonNode.Parse(new AcaManifestGenerator().SpecJson(await App(type), config, new AcaTargetConfig()))!["properties"]!["configuration"]!["runtime"];

        (await Runtime("project.v1"))!.ToJsonString().ShouldBe("""{"dotnet":{"autoConfigureDataProtection":true}}""");
        (await Runtime("container.v0")).ShouldBeNull();
        var job = await new AcaManifestGenerator().WriteJobSpecAsync(await App("project.v1"), config, new AcaTargetConfig(), _dir.Path, TimeSpan.FromMinutes(1), Ct);
        (await File.ReadAllTextAsync(job, Ct)).ShouldNotContain("runtime");
    }
}
