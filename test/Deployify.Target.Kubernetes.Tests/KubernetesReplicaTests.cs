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

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class KubernetesReplicaTests
{
    [Theory]
    [InlineData(3, null, 3)]
    [InlineData(3, 2, 2)] // the environment wins
    [InlineData(null, null, 1)] // the default
    public async Task Replicas_AreTheDeploymentsReplicas(int? replicas, int? count, int expected)
        => (await new KubernetesManifestGenerator().GenerateAsync(Fixtures.SingleService("api").WithReplicas("api", replicas),
            Fixtures.KubernetesConfig().WithCount("api", count), new KubernetesTargetConfig(), TestContext.Current.CancellationToken)).Single().Replicas.ShouldBe(expected);

    [Fact]
    public async Task AServiceWithAWritableVolume_RunsOnePod_AndSaysSo()
    {
        var manifest = Fixtures.SingleService("api").WithReplicas("api", 3);
        manifest.Resources["api"].ExtensionData = new()
        {
            ["volumes"] = JsonDocument.Parse("""[{ "name": "data", "target": "/data", "readOnly": false }]""").RootElement
        };
        using var log = new WarningLoggers();

        var svc = (await new KubernetesManifestGenerator(log.CreateLogger("test")).GenerateAsync(manifest, Fixtures.KubernetesConfig(), new KubernetesTargetConfig(),
            TestContext.Current.CancellationToken)).Single();

        svc.Replicas.ShouldBe(1);
        log.Warnings.ShouldHaveSingleItem().ShouldContain("not the 3 replicas of the AppHost");
    }
}
