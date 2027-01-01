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

namespace Deployify.Target.Radius.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> in the Bicep file.</summary>
public sealed class RadiusProbeTests
{
    private static async Task<string> BicepAsync(string settings, params ResourceProbe[] probes)
    {
        var config = RadiusFixtures.Config(settings);
        var app = await new RadiusAppGenerator().GenerateAsync(RadiusFixtures.Manifest().WithProbes("api", probes), config,
            RadiusTargetConfig.From(config), TestContext.Current.CancellationToken);
        return app.ToBicep().ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task ReadinessAndLiveness_AreWritten_AndStartupDelaysLiveness()
    {
        var bicep = await BicepAsync("{}", Probes.Startup(), Probes.Readiness(), Probes.Liveness());

        bicep.ShouldContain("""
                  readinessProbe: {
                    kind: 'httpGet'
                    containerPort: 8080
                    path: '/health'
                    periodSeconds: 5
                    timeoutSeconds: 1
                    failureThreshold: 4
                  }
            """.ReplaceLineEndings("\n"));
        bicep.ShouldContain("""
                  livenessProbe: {
                    kind: 'httpGet'
                    containerPort: 8080
                    path: '/alive'
                    initialDelaySeconds: 100
            """.ReplaceLineEndings("\n"));
        bicep.ShouldNotContain("startup");
    }

    [Fact]
    public async Task TheEnvironmentsPath_ReplacesReadiness_AndEmptyTurnsBothOff()
    {
        var own = await BicepAsync("""{ "Services": { "api": { "HealthCheckPath": "/mine" } } }""", Probes.Readiness(), Probes.Liveness());
        var off = await BicepAsync("""{ "Services": { "api": { "HealthCheckPath": "" } } }""", Probes.Readiness(), Probes.Liveness());

        own.Split("readinessProbe").Length.ShouldBe(2, "one, not two");
        own.ShouldContain("'/mine'");
        own.ShouldContain("'/alive'");
        off.ShouldNotContain("Probe");
    }
}
