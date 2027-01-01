using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as Railway's one health check, which goes to the port in PORT.</summary>
public sealed class RailwayProbeTests
{
    private static async Task<(string? Path, string? Port, IReadOnlyList<string> Warnings)> CheckAsync(string name, ResourceProbe[] probes, string? path = null)
    {
        var config = RailwayFixtures.Config(c => c.Services[name] = new RailwayServiceConfig { HealthCheckPath = path });
        var app = await new RailwayGenerator().GenerateAsync(RailwayFixtures.ShopManifest().WithProbes(name, probes), config,
            RailwayTargetConfig.From(config), _ => null, TestContext.Current.CancellationToken);
        var node = app.Find($"service.{name}")!.Node;
        return ((string?)node["deploy"]!["healthcheckPath"], (string?)node["variables"]!["PORT"]?["value"],
            [.. app.Warnings.Where(w => w.Contains("probe"))]);
    }

    [Fact]
    public async Task Liveness_ComesFirst_AndPortIsSet_SoTheCheckReachesTheApp()
    {
        var (path, port, warnings) = await CheckAsync("api", [Probes.Readiness(), Probes.Liveness()]);

        path.ShouldBe("/alive");
        port.ShouldNotBeNullOrEmpty();
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheEnvironmentsPath_Wins_AndSetsPortToo()
    {
        var (path, port, _) = await CheckAsync("api", [Probes.Liveness()], "mine");

        path.ShouldBe("/mine");
        port.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task WithoutACheck_NothingChanges()
    {
        (await CheckAsync("api", [])).ShouldSatisfyAllConditions(c => c.Path.ShouldBeNull(), c => c.Port.ShouldBeNull());
        (await CheckAsync("api", [Probes.Liveness()], "")).ShouldSatisfyAllConditions(c => c.Path.ShouldBeNull(), c => c.Port.ShouldBeNull());
    }

    [Fact]
    public async Task APortTheAppHostSets_IsKept()
        => (await CheckAsync("catalog", [Probes.Liveness()])).Port.ShouldBe("9000");
}
