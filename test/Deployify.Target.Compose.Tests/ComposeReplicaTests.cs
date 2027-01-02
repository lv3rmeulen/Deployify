using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class ComposeReplicaTests
{
    private static AspireManifest Api(bool external)
    {
        var manifest = Fixtures.SingleService("api").WithReplicas("api", 3);
        manifest.Resources["api"].Bindings!["http"].IsExternal = external;
        return manifest;
    }

    private static async Task<(ComposeService Service, IReadOnlyList<string> Warnings)> ServiceAsync(AspireManifest manifest, int? count = null)
    {
        using var log = new WarningLoggers();
        var generator = new ComposeFileGenerator(log.CreateLogger("test"));
        var config = Fixtures.ComposeConfig().WithCount("api", count);
        await generator.GenerateAsync(manifest, config, new ComposeTargetConfig(), TestContext.Current.CancellationToken); // apply generates more than once
        return ((await generator.GenerateAsync(manifest, config, new ComposeTargetConfig(), TestContext.Current.CancellationToken)).Single(), log.Warnings);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData(2, 2)] // the environment wins
    public async Task Replicas_AreTheContainers(int? count, int expected)
    {
        var (service, warnings) = await ServiceAsync(Api(external: false), count);

        service.Replicas.ShouldBe(expected);
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task AServiceThatPublishesAPort_RunsOneContainer_AndSaysSoOnce()
    {
        var (service, warnings) = await ServiceAsync(Api(external: true));

        service.Replicas.ShouldBe(1);
        warnings.ShouldHaveSingleItem().ShouldContain("not the 3 replicas of the AppHost: it publishes 8080/tcp");
    }

    [Fact]
    public async Task AServiceWithADaprSidecar_RunsOneContainer_AndSaysSoOnce()
    {
        var manifest = Api(external: false);
        manifest.Resources["api"].Annotations![DaprConstants.EnabledAnnotation] = "true";

        var (service, warnings) = await ServiceAsync(manifest);

        service.Replicas.ShouldBe(1);
        warnings.ShouldHaveSingleItem().ShouldContain("Dapr sidecar");
    }

    [Fact]
    public async Task ACountOfTheEnvironment_ThatCantRun_StillStops()
        => (await Should.ThrowAsync<InvalidOperationException>(() => ServiceAsync(Api(external: true), 2))).Message.ShouldContain("count of 2");
}
