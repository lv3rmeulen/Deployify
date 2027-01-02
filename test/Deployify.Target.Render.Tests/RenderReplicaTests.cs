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

namespace Deployify.Target.Render.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class RenderReplicaTests
{
    [Theory]
    [InlineData(3, null, null, 3)]
    [InlineData(3, 2, null, 2)] // the service in this environment
    [InlineData(3, 2, 4, 4)] // serviceOverrides
    [InlineData(null, null, null, 1)] // the default
    public async Task Replicas_AreTheInstances(int? replicas, int? service, int? count, int expected)
    {
        var config = RenderFixtures.Config(c => c.Services["api"] = new RenderServiceConfig { Instances = service }).WithCount("api", count);
        var render = await new RenderGenerator().GenerateAsync(RenderFixtures.ShopManifest().WithReplicas("api", replicas), config,
            RenderTargetConfig.From(config), null, _ => null, TestContext.Current.CancellationToken);

        render.Services.Single(s => s.Resource == "api").Instances.ShouldBe(expected);
    }
}
