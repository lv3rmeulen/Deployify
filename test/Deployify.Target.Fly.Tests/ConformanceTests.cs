using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Plugin.Testing;
using Shouldly;
using Xunit;

namespace Deployify.Target.Fly.Tests;

/// <summary>Runs the SDK's conformance checks against the plugin, in process and without a Fly account.</summary>
public sealed class ConformanceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _output = Directory.CreateTempSubdirectory("deployify-fly-conformance-").FullName;

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public async Task ThePlugin_KeepsTheContracts()
    {
        // Point the key variable somewhere unset, so the run stays offline whatever the machine has.
        var config = FlyFixtures.Config(c => c.TokenVariable = "DEPLOYIFY_TEST_NO_SUCH_TOKEN");

        var report = await PluginConformance.RunInProcessAsync(
            p => p.Named("fly", "1.0.0").AddTarget<FlyDeploymentTarget>(FlyDeploymentTarget.Id, "Fly.io",
                t =>
                {
                    t.ConfigKey = FlyTargetConfig.Key;
                    t.WithConfigSchema<FlyTargetConfig>();
                }),
            FlyDeploymentTarget.Id,
            new ConformanceOptions { Manifest = FlyFixtures.ShopManifest(), Config = config, OutputDirectory = _output },
            Ct);

        report.Passed.ShouldBeTrue(report.ToString());
    }
}
