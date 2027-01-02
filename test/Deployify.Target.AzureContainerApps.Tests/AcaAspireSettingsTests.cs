using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>What the AppHost sets with Aspire's own <c>PublishAsAzureContainerApp</c>, read from the Bicep file Aspire writes.</summary>
public sealed class AcaAspireSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>As Aspire 17 writes it: <c>--</c> comes before what a callback added.</summary>
    private const string Customized = """
        @description('The location for the resource(s) to be deployed.')
        param location string = resourceGroup().location

        param api_containerport string

        resource api 'Microsoft.App/containerApps@2025-10-02-preview' = {
          name: 'api'
          location: location
          properties: {
            configuration: {
              activeRevisionsMode: 'Single'
              ingress: {
                external: true
                targetPort: int(api_containerport)
                transport: 'http'
                --customDomains: [
                  {
                    name: domain
                    bindingType: (cert != '') ? 'SniEnabled' : 'Disabled'
                    certificateId: (cert != '') ? '${aca_outputs_id}/managedCertificates/${cert}' : null
                  }
                ]
                --stickySessions: {
                  affinity: 'sticky'
                }
              }
              registries: [
                {
                  server: aca_outputs_endpoint
                  identity: aca_outputs_identity_id
                }
              ]
              --maxInactiveRevisions: 5
              runtime: {
                dotnet: {
                  autoConfigureDataProtection: true
                }
              }
            }
            environmentId: aca_outputs_id
            template: {
              containers: [
                {
                  probes: [
                    {
                      httpGet: {
                        path: '/health'
                        port: int(api_containerport)
                      }
                      type: 'Readiness'
                    }
                  ]
                  image: api_containerimage
                  name: 'api'
                  env: [
                    {
                      name: 'HTTP_PORTS'
                      value: api_containerport
                    }
                    {
                      name: 'AZURE_CLIENT_ID'
                      value: api_identity_outputs_clientid
                    }
                    --{
                      name: 'EXTRA'
                      value: 'it\'s "on"'
                    }
                  ]
                  --resources: {
                    cpu: json('0.5')
                  }
                  volumeMounts: [
                    {
                      volumeName: 'v0'
                      mountPath: '/data'
                    }
                  ]
                }
                --{
                  image: 'busybox:1'
                  name: 'sidecar'
                }
              ]
              scale: {
                minReplicas: 1
                --maxReplicas: 20
                --rules: [
                  {
                    name: 'busy'
                    http: {
                      metadata: {
                        concurrentRequests: '50'
                      }
                    }
                  }
                ]
              }
              volumes: [
                {
                  name: 'v0'
                  storageType: 'AzureFile'
                  storageName: aca_outputs_volumes_api_0
                }
              ]
            }
            --workloadProfileName: 'D4'
          }
          identity: {
            type: 'UserAssigned'
            userAssignedIdentities: {
              '${aca_outputs_identity_id}': { }
            }
          }
          --tags: {
            mode: mode // from a parameter
          }
        }
        """;

    private static AspireManifest Manifest(string bicep, string settings = "{}")
    {
        using var dir = new AcaFixtures.TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "api.bicep"), bicep);
        return JsonSerializer.Deserialize<AspireManifest>($$"""
            { "resources": {
                "mode": { "type": "parameter.v0", "value": "{mode.inputs.value}", "inputs": { "value": { "type": "string" } } },
                "api": { "type": "project.v1", "path": "../Api/Api.csproj",
                  "deployment": { "type": "azure.bicep.v0", "path": "api.bicep", "params": {
                    "mode": "{mode.value}", "domain": "{domain.value}", "cert": "{cert.value}", "api_containerport": "{api.containerPort}", "aca_outputs_id": "{aca.outputs.ID}" } },
                  "env": { "HTTP_PORTS": "{api.bindings.http.targetPort}" },
                  "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": true } } },
                "deployify": { "type": "deployify.v0", "settings": {{settings}} } } }
            """)!.WithAzureModules(dir.Path).WithTargetSettings();
    }

    private static async Task<AcaApp> AppAsync(AspireManifest manifest, string aca = "{}")
    {
        var config = AcaFixtures.AcaConfig();
        config.Parameters["mode"] = "prod";
        var cfg = JsonSerializer.Deserialize<AcaTargetConfig>(aca, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return (await new AcaManifestGenerator().GenerateAsync(manifest, config, cfg, Ct)).Single(a => a.Name == "api");
    }

    private static JsonNode Spec(AcaApp app) => JsonNode.Parse(new AcaManifestGenerator().SpecJson(app, AcaFixtures.AcaConfig(), new AcaTargetConfig()))!;

    private static string Plain => string.Join('\n', Customized.ReplaceLineEndings("\n").Split('\n').Aggregate(
        (Lines: new List<string>(), Skip: (string?)null), (state, line) =>
        {
            var indent = line[..(line.Length - line.TrimStart().Length)];
            if (state.Skip is not null)
            {
                return (state.Lines, line == state.Skip ? null : state.Skip);
            }

            if (!line.TrimStart().StartsWith("--"))
            {
                state.Lines.Add(line);
                return state;
            }

            return (state.Lines, line.EndsWith('{') ? indent + "}" : line.EndsWith('[') ? indent + "]" : null);
        }).Lines);

    [Fact]
    public async Task WhatACallbackSets_ReachesTheApp()
    {
        var app = await AppAsync(Manifest(Customized.Replace("--", "")));

        app.SettingsProblem.ShouldBeNull();
        (app.Cpu, app.Memory, app.MinReplicas, app.MaxReplicas).ShouldBe((0.5, "1Gi", 0, 20));
        var spec = Spec(app);
        var properties = spec["properties"]!;
        properties["workloadProfileName"]!.ToString().ShouldBe("D4");
        properties["configuration"]!["maxInactiveRevisions"]!.GetValue<int>().ShouldBe(5);
        properties["configuration"]!["ingress"]!["stickySessions"]!["affinity"]!.ToString().ShouldBe("sticky");
        properties["template"]!["scale"]!["rules"]![0]!["http"]!["metadata"]!["concurrentRequests"]!.ToString().ShouldBe("50");
        properties["template"]!["containers"]!.AsArray().Select(c => c!["name"]!.ToString()).ShouldBe(["api", "sidecar"]);
        properties["template"]!["containers"]![0]!["env"]!.AsArray().Single(e => e!["name"]!.ToString() == "EXTRA")!["value"]!.ToString().ShouldBe("it's \"on\"");
        spec["tags"]!["mode"]!.ToString().ShouldBe("prod");
    }

    [Fact]
    public void WhatAspireWritesItself_IsNoCustomization_ExceptProbesItCantRead()
    {
        var customization = AspireContainerApp.Read(Manifest(Plain).Resources["api"])!;

        customization.Settings.ToJsonString().ShouldBe("""{"container":{},"resource":{}}""");
        customization.Left.ShouldBe(["container.probes"]);
        AspireContainerApp.Read(Manifest("resource api 'Microsoft.Storage/storageAccounts@2025-01-01' = {\n}").Resources["api"]).ShouldBeNull();
    }

    [Fact]
    public async Task DeployifysOwnSettings_AndTheEnvironments_GoBeforeIt()
    {
        var manifest = Manifest(Customized.Replace("--", ""), """{ "azureContainerApps": { "api": { "maxReplicas": 8, "memory": "2Gi" } } }""");

        var app = await AppAsync(manifest, """{ "services": { "api": { "maxReplicas": 6 } } }""");

        (app.Cpu, app.Memory, app.MaxReplicas).ShouldBe((1, "2Gi", 6));
        Spec(app)["properties"]!["workloadProfileName"]!.ToString().ShouldBe("D4");
    }

    [Theory]
    [InlineData("minReplicas: 2", 2, 3)]
    [InlineData("minReplicas: 5", 5, 5)] // also how WithReplicas gets there
    public async Task MinReplicas_RaiseTheMaximum(string scale, int min, int max)
    {
        var app = await AppAsync(Manifest(Plain.Replace("minReplicas: 1", scale)));

        (app.MinReplicas, app.MaxReplicas).ShouldBe((min, max));
    }

    [Theory]
    [InlineData("external: true", "external: false", "false")]
    [InlineData("external: true", "external: true", "true")]
    public async Task Ingress_FollowsTheCallback(string from, string to, string external)
        => Spec(await AppAsync(Manifest(Plain.Replace(from, to))))["properties"]!["configuration"]!["ingress"]!["external"]!.ToString().ShouldBe(external);

    [Fact]
    public async Task ItSurvivesAStateFile_WithoutTheBicepFile()
    {
        var stored = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(Manifest(Customized.Replace("--", ""))))!;

        (await AppAsync(stored)).MaxReplicas.ShouldBe(20);
    }

    [Theory]
    [InlineData("activeRevisionsMode: 'Single'", "activeRevisionsMode: 'Multiple'", "properties.configuration.activeRevisionsMode")]
    [InlineData("minReplicas: 1", "minReplicas: int(least)", "properties.template.scale.minReplicas")]
    [InlineData("minReplicas: 1", "cooldownPeriod: 30 * 2", "properties.template.scale.cooldownPeriod")]
    [InlineData("  name: 'api'\n  location", "  name: 'api\n  location", "anything it sets")]
    public async Task WhatCantBeTakenOver_IsNamedOnce(string from, string to, string left)
    {
        using var loggers = new WarningLoggers();
        using var dir = new AcaFixtures.TempDir();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), loggers.CreateLogger<AcaDeploymentTarget>()) { Runner = new FakeProcessRunner() };
        var manifest = Manifest(Plain.Replace(from, to));

        await target.GenerateAsync(manifest, AcaFixtures.AcaConfig(), dir.Path, Ct);
        await target.GenerateAsync(manifest, AcaFixtures.AcaConfig(), dir.Path, Ct);

        var warning = loggers.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("customizes api with PublishAsAzureContainerApp");
        warning.ShouldContain(left);
        warning.ShouldContain("aca.services.api");
    }

    [Fact]
    public async Task ProbesThatAddDeployifyWrote_ArentMissing()
    {
        using var loggers = new WarningLoggers();
        using var dir = new AcaFixtures.TempDir();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), loggers.CreateLogger<AcaDeploymentTarget>()) { Runner = new FakeProcessRunner() };

        await target.GenerateAsync(Manifest(Plain, """{ "probes": { "api": [ { "type": "readiness", "endpoint": "http", "path": "/health" } ] } }"""),
            AcaFixtures.AcaConfig(), dir.Path, Ct);

        loggers.Warnings.ShouldBeEmpty();
    }
}
