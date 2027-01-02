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

namespace Deployify.Target.Nomad.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class NomadReplicaTests
{
    [Theory]
    [InlineData(3, null, 3)]
    [InlineData(3, 2, 2)] // the environment wins
    [InlineData(null, null, 1)] // the default
    [InlineData(0, null, 0)]
    public async Task Replicas_AreTheGroupsCount(int? replicas, int? count, int expected)
        => (await new JobGenerator(NullLogger<JobGenerator>.Instance).GenerateAsync(Fixtures.SingleService("api").WithReplicas("api", replicas),
            Fixtures.DefaultConfig().WithCount("api", count), TestContext.Current.CancellationToken)).Single().Count.ShouldBe(expected);
}
