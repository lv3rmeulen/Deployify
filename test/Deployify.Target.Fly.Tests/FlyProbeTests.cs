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

namespace Deployify.Target.Fly.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as the one check of an app's Machines.</summary>
public sealed class FlyProbeTests
{
    private static async Task<(DesiredApp App, GeneratedFly Fly)> AppAsync(string name, ResourceProbe[] probes, string? path = null)
    {
        var config = FlyFixtures.Config(c => c.Services[name] = new FlyServiceConfig { HealthCheckPath = path });
        var fly = await new FlyGenerator().GenerateAsync(
            FlyFixtures.ShopManifest().WithProbes(name, probes), config, FlyTargetConfig.From(config), null, TestContext.Current.CancellationToken);
        return (fly.Apps.Single(a => a.Resource == name), fly);
    }

    [Fact]
    public async Task Readiness_IsTheCheck_AndStartupItsGracePeriod()
    {
        var (app, _) = await AppAsync("api", [Probes.Liveness(endpoint: "https"), Probes.Readiness(endpoint: "https"), Probes.Startup()]);

        app.HealthCheck.ShouldBe(new FlyHealthCheck(app.HttpPort!.Value, "/health", false, "5s", "1s", "100s"));
    }

    [Theory]
    [InlineData("/mine", "/mine")]
    [InlineData("", null)]
    public async Task TheEnvironmentsPath_Wins(string path, string? expected)
        => ((await AppAsync("api", [Probes.Readiness()], path)).App.HealthCheck?.Path).ShouldBe(expected);

    [Fact]
    public async Task Liveness_StandsInForReadiness()
        => (await AppAsync("api", [Probes.Startup(), Probes.Liveness()])).App.HealthCheck!.Path.ShouldBe("/alive");

    [Fact]
    public async Task NoProbes_NoCheck() => (await AppAsync("api", [])).App.HealthCheck.ShouldBeNull();
}
