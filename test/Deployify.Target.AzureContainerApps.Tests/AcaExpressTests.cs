using System.IO;
using System.Text.Json;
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

/// <summary><c>AsExpress</c> in the AppHost: Deployify uses a regular environment, and says so.</summary>
public sealed class AcaExpressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("environmentMode: 'Express'", false, true)]
    [InlineData("environmentMode: 'Express'", true, false)] // listed in ignoreResources
    [InlineData("zoneRedundant: true", false, false)]
    public async Task Express_IsWarnedAboutOnce(string property, bool ignored, bool warns)
    {
        using var dir = new AcaFixtures.TempDir();
        using var loggers = new WarningLoggers();
        File.WriteAllText(Path.Combine(dir.Path, "aca.module.bicep"), $$"""
            resource aca 'Microsoft.App/managedEnvironments@2026-03-02-preview' = {
              properties: {
                {{property}}
              }
            }
            """);
        var manifest = JsonSerializer.Deserialize<AspireManifest>("""
            { "resources": {
                "aca": { "type": "azure.bicep.v0", "path": "aca.module.bicep" },
                "web": { "type": "project.v1", "path": "../Web/Web.csproj", "deployment": { "type": "azure.bicep.v0", "path": "web.bicep",
                  "params": { "aca_outputs_id": "{aca.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_ID}" } } } } }
            """)!.WithAzureModules(dir.Path);
        var config = AcaFixtures.AcaConfig();
        if (ignored)
        {
            config.IgnoreResources.Add("aca");
        }

        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), loggers.CreateLogger<AcaDeploymentTarget>()) { Runner = new FakeProcessRunner() };
        await target.GenerateAsync(manifest, config, dir.Path, Ct);
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        if (warns)
        {
            loggers.Warnings.ShouldHaveSingleItem().ShouldContain("AsExpress");
        }
        else
        {
            loggers.Warnings.ShouldBeEmpty();
        }
    }
}
