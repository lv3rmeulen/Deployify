using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Plugin.Testing;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>Runs the SDK's conformance checks against the plugin, in process and without a Railway account.</summary>
public sealed class ConformanceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _output = Directory.CreateTempSubdirectory("deployify-railway-conformance-").FullName;

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public async Task ThePlugin_KeepsTheContracts()
    {
        var config = RailwayFixtures.Config();
        // Point the token variable somewhere unset, so the run stays offline whatever the machine has.
        config.TargetConfig[RailwayTargetConfig.Key] = System.Text.Json.JsonSerializer.SerializeToElement(
            new RailwayTargetConfig { ProjectId = RailwayFixtures.ProjectId, TokenVariable = "DEPLOYIFY_TEST_NO_SUCH_TOKEN" });

        var report = await PluginConformance.RunInProcessAsync(
            p => p.Named("railway", "1.0.0").AddTarget<RailwayDeploymentTarget>(RailwayDeploymentTarget.Id, "Railway",
                t =>
                {
                    t.ConfigKey = RailwayTargetConfig.Key;
                    t.WithConfigSchema<RailwayTargetConfig>();
                }),
            RailwayDeploymentTarget.Id,
            new ConformanceOptions { Manifest = RailwayFixtures.ShopManifest(), Config = config, OutputDirectory = _output },
            Ct);

        report.Passed.ShouldBeTrue(report.ToString());
    }
}
