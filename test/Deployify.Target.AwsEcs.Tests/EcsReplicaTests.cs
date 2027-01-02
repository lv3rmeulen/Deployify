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

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class EcsReplicaTests
{
    [Theory]
    [InlineData(3, null, 3)]
    [InlineData(3, 2, 2)] // the environment wins
    [InlineData(null, null, 1)] // the default
    public async Task Replicas_AreTheDesiredCount(int? replicas, int? count, int expected)
        => (await new EcsTaskDefinitionGenerator().GenerateAsync(EcsFixtures.SingleService("api").WithReplicas("api", replicas),
            EcsFixtures.EcsConfig().WithCount("api", count), new EcsTargetConfig(), TestContext.Current.CancellationToken)).Single().DesiredCount.ShouldBe(expected);
}
