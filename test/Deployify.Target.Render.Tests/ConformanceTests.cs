using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Plugin.Testing;
using Shouldly;
using Xunit;

namespace Deployify.Target.Render.Tests;

/// <summary>Runs the SDK's conformance checks against the plugin, in process and without a Render account.</summary>
public sealed class ConformanceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _output = Directory.CreateTempSubdirectory("deployify-render-conformance-").FullName;

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [Fact]
    public async Task ThePlugin_KeepsTheContracts()
    {
        // Point the key variable somewhere unset, so the run stays offline whatever the machine has.
        var config = RenderFixtures.Config(c => c.TokenVariable = "DEPLOYIFY_TEST_NO_SUCH_TOKEN");

        var report = await PluginConformance.RunInProcessAsync(
            p => p.Named("render", "1.0.0").AddTarget<RenderDeploymentTarget>(RenderDeploymentTarget.Id, "Render",
                t =>
                {
                    t.ConfigKey = RenderTargetConfig.Key;
                    t.WithConfigSchema<RenderTargetConfig>();
                }),
            RenderDeploymentTarget.Id,
            new ConformanceOptions { Manifest = RenderFixtures.ShopManifest(), Config = config, OutputDirectory = _output },
            Ct);

        report.Passed.ShouldBeTrue(report.ToString());
    }
}
