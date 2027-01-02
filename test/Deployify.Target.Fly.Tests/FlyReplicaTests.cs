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

namespace Deployify.Target.Fly.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class FlyReplicaTests
{
    [Theory]
    [InlineData(3, null, null, 3)]
    [InlineData(3, 2, null, 2)] // the service in this environment
    [InlineData(3, 2, 4, 4)] // serviceOverrides
    [InlineData(null, null, null, 1)] // the default
    public async Task Replicas_AreTheMachines(int? replicas, int? service, int? count, int expected)
    {
        var config = FlyFixtures.Config(c => c.Services["api"] = new FlyServiceConfig { Instances = service }).WithCount("api", count);
        var fly = await new FlyGenerator().GenerateAsync(FlyFixtures.ShopManifest().WithReplicas("api", replicas), config,
            FlyTargetConfig.From(config), null, TestContext.Current.CancellationToken);

        fly.Apps.Single(a => a.Resource == "api").Instances.ShouldBe(expected);
    }
}
