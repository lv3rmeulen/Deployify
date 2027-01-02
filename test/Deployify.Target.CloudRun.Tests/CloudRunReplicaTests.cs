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

namespace Deployify.Target.CloudRun.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class CloudRunReplicaTests
{
    [Theory]
    [InlineData(2, null, 2, 3)] // the least it runs; Cloud Run scales it up to maxInstances
    [InlineData(5, null, 5, 5)]
    [InlineData(5, 1, 1, 1)] // the environment's count is the most it runs
    [InlineData(null, null, 0, 3)]
    public async Task Replicas_AreTheLeastInstances(int? replicas, int? count, int min, int max)
    {
        var config = Fixtures.Config().WithCount("web", count);
        var service = (await new CloudRunManifestGenerator().GenerateAsync(Fixtures.Manifest().WithReplicas("web", replicas), config,
            new CloudRunTargetConfig { Region = "europe-west1" }, "123456", TestContext.Current.CancellationToken)).Single(s => s.Name == "web");

        (service.MinInstances, service.MaxInstances).ShouldBe((min, max));
    }
}
