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

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the environment's own settings go before.</summary>
public sealed class AcaReplicaTests
{
    [Theory]
    [InlineData(2, null, "{}", 2, 3)] // the least it runs; Container Apps scales it up to maxReplicas
    [InlineData(5, null, "{}", 5, 5)]
    [InlineData(5, 1, "{}", 1, 1)] // the environment's count is the most it runs
    [InlineData(5, null, """{ "minReplicas": 1, "maxReplicas": 4 }""", 1, 4)] // the service in this environment
    public async Task Replicas_AreTheLeastReplicas(int replicas, int? count, string service, int min, int max)
    {
        var cfg = JsonSerializer.Deserialize<AcaTargetConfig>($$"""{ "services": { "api": {{service}} } }""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var app = (await new AcaManifestGenerator().GenerateAsync(AcaFixtures.SingleService("api").WithReplicas("api", replicas),
            AcaFixtures.AcaConfig().WithCount("api", count), cfg, TestContext.Current.CancellationToken)).Single();

        (app.MinReplicas, app.MaxReplicas).ShouldBe((min, max));
    }
}
