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

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as App Platform's health and liveness checks.</summary>
public sealed class DoProbeTests
{
    private static async Task<(ServiceSpec Spec, IReadOnlyList<string> Warnings)> ServiceAsync(string name, ResourceProbe[] probes, string? path = null)
    {
        var config = DoFixtures.Config(c => c.Services[name] = new DoServiceConfig { HealthCheckPath = path });
        var app = await new AppSpecGenerator().GenerateAsync(DoFixtures.ShopManifest().WithProbes(name, probes), config,
            DoTargetConfig.From(config), _ => null, TestContext.Current.CancellationToken);
        return (app.Spec.Services!.Single(s => s.Name == name), app.Warnings);
    }

    [Fact]
    public async Task ReadinessAndLiveness_EachGetTheirCheck_AndStartupDelaysLiveness()
    {
        var (spec, _) = await ServiceAsync("api", [Probes.Startup(), Probes.Readiness(), Probes.Liveness()]);

        var ready = spec.HealthCheck!;
        (ready.HttpPath, ready.InitialDelaySeconds, ready.PeriodSeconds, ready.TimeoutSeconds, ready.SuccessThreshold, ready.FailureThreshold)
            .ShouldBe(("/health", null, 5, 1, 2, 4));
        ready.Port.ShouldBe(spec.HttpPort);
        var alive = spec.LivenessHealthCheck!;
        (alive.HttpPath, alive.InitialDelaySeconds, alive.PeriodSeconds, alive.TimeoutSeconds, alive.SuccessThreshold, alive.FailureThreshold)
            .ShouldBe(("/alive", 100, 20, 3, null, 6));
    }

    [Fact]
    public async Task ValuesOutsideTheLimits_AreBroughtWithinThem()
    {
        var (spec, _) = await ServiceAsync("api", [Probes.Readiness() with { PeriodSeconds = 1000, FailureThreshold = 500 }]);

        (spec.HealthCheck!.PeriodSeconds, spec.HealthCheck.FailureThreshold).ShouldBe((300, 50));
    }

    [Fact]
    public async Task TheEnvironmentsPath_ReplacesReadiness_AndEmptyTurnsBothOff()
    {
        var own = (await ServiceAsync("api", [Probes.Readiness(), Probes.Liveness()], "/mine")).Spec;
        var off = (await ServiceAsync("api", [Probes.Readiness(), Probes.Liveness()], "")).Spec;

        (own.HealthCheck!.HttpPath, own.LivenessHealthCheck!.HttpPath).ShouldBe(("/mine", "/alive"));
        off.HealthCheck.ShouldBeNull();
        off.LivenessHealthCheck.ShouldBeNull();
    }

    [Fact]
    public async Task AnInternalService_IsCheckedOnItsInternalPort()
        => (await ServiceAsync("catalog", [Probes.Liveness()])).Spec.LivenessHealthCheck!.Port.ShouldBe(9000);
}
