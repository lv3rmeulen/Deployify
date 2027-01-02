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

namespace Deployify.Target.Railway.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class RailwayReplicaTests
{
    [Theory]
    [InlineData(3, null, null, 3)]
    [InlineData(3, 2, null, 2)] // the service in this environment
    [InlineData(3, 2, 4, 4)] // serviceOverrides
    [InlineData(null, null, null, 1)] // the default
    public async Task Replicas_AreTheServicesReplicas(int? replicas, int? service, int? count, int expected)
    {
        var config = RailwayFixtures.Config(c => c.Services["api"] = new RailwayServiceConfig { Replicas = service }).WithCount("api", count);
        var app = await new RailwayGenerator().GenerateAsync(RailwayFixtures.ShopManifest().WithReplicas("api", replicas), config,
            RailwayTargetConfig.From(config), _ => null, TestContext.Current.CancellationToken);

        ((int)app.Find("service.api")!.Node["deploy"]!["numReplicas"]!).ShouldBe(expected);
    }
}
