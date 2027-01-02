using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>The AppHost's <c>PublishAsKubernetesService</c>, which Deployify can't apply.</summary>
public sealed class KubernetesAspireCustomizationTests
{
    [Fact]
    public async Task ACustomizedService_IsWarnedAbout_Once()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Annotations = new()
        {
            [TargetSettings.Annotation(AspireCustomizations.ManifestKey)] = $"""["{AspireCustomizations.Kubernetes}"]"""
        };
        using var loggers = new WarningLoggers();
        var generator = new KubernetesManifestGenerator(loggers.CreateLogger<KubernetesManifestGenerator>());

        for (var i = 0; i < 2; i++) // a run generates more than once
        {
            await generator.GenerateAsync(manifest, Fixtures.KubernetesConfig(), new KubernetesTargetConfig(), TestContext.Current.CancellationToken);
        }

        loggers.Warnings.ShouldHaveSingleItem().ShouldStartWith("api is customized with PublishAsKubernetesService");
    }

    [Fact]
    public async Task WithoutCustomizations_ThereIsNoWarning()
    {
        using var loggers = new WarningLoggers();

        await new KubernetesManifestGenerator(loggers.CreateLogger<KubernetesManifestGenerator>()).GenerateAsync(
            Fixtures.SimpleManifest(), Fixtures.KubernetesConfig(), new KubernetesTargetConfig(), TestContext.Current.CancellationToken);

        loggers.Warnings.ShouldBeEmpty();
    }
}
