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

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class DoReplicaTests
{
    [Theory]
    [InlineData(3, null, null, 3)]
    [InlineData(3, 2, null, 2)] // the service in this environment
    [InlineData(3, 2, 4, 4)] // serviceOverrides
    [InlineData(null, null, null, 1)] // the default
    public async Task Replicas_AreTheInstanceCount(int? replicas, int? service, int? count, int expected)
    {
        var config = DoFixtures.Config(c => c.Services["api"] = new DoServiceConfig { InstanceCount = service }).WithCount("api", count);
        var app = await new AppSpecGenerator().GenerateAsync(DoFixtures.ShopManifest().WithReplicas("api", replicas), config,
            DoTargetConfig.From(config), _ => null, TestContext.Current.CancellationToken);

        app.Spec.Services!.Single(s => s.Name == "api").InstanceCount.ShouldBe(expected);
    }
}
