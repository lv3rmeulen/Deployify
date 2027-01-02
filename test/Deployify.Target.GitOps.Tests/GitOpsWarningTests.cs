using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

public sealed class GitOpsWarningTests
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

        await new ArgoCdDeploymentTarget(Substitute.For<IPublisher>(), loggers, Fixtures.Tools()).GenerateAsync(
            manifest, Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout")), dir.Path, TestContext.Current.CancellationToken);

        loggers.Warnings.ShouldContain(w => w.StartsWith("api has bind mounts"));
    }
}
