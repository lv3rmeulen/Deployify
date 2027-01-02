using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Tests.Shared;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

public sealed class HelmWarningTests
{
    [Fact]
    public async Task WarningsOfTheKubernetesManifests_AreShown()
    {
        var manifest = Fixtures.Manifest();
        manifest.Resources["api"].ExtensionData = new()
        {
            ["bindMounts"] = JsonDocument.Parse("""[{ "source": "./conf", "target": "/conf" }]""").RootElement
        };
        using var loggers = new WarningLoggers();
        using var dir = new TempDir();

        await new HelmDeploymentTarget(Substitute.For<IPublisher>(), loggers, new FakeProcessRunner())
            .GenerateAsync(manifest, Fixtures.Config(), dir.Path, TestContext.Current.CancellationToken);

        loggers.Warnings.ShouldContain(w => w.StartsWith("api has bind mounts"));
    }
}
