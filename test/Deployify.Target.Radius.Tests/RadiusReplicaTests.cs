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

namespace Deployify.Target.Radius.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class RadiusReplicaTests
{
    [Theory]
    [InlineData(3, "{}", null, 3)]
    [InlineData(3, """{ "Services": { "api": { "Replicas": 2 } } }""", null, 2)] // the service in this environment
    [InlineData(3, "{}", 4, 4)] // serviceOverrides
    [InlineData(null, "{}", null, 1)] // the default
    public async Task Replicas_AreTheContainersReplicas(int? replicas, string settings, int? count, int expected)
    {
        var config = RadiusFixtures.Config(settings).WithCount("api", count);
        var app = await new RadiusAppGenerator().GenerateAsync(RadiusFixtures.Manifest().WithReplicas("api", replicas), config,
            RadiusTargetConfig.From(config), TestContext.Current.CancellationToken);

        app.Containers.Single(c => c.Resource == "api").Replicas.ShouldBe(expected);
    }
}
