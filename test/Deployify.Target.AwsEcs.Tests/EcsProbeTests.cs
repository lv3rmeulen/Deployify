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

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as a container health check, which runs inside the container.</summary>
public sealed class EcsProbeTests
{
    private static async Task<JsonElement> ContainerAsync(bool generate, params ResourceProbe[] probes)
    {
        var generator = new EcsTaskDefinitionGenerator();
        var config = EcsFixtures.EcsConfig();
        var cfg = new EcsTargetConfig { GenerateHealthChecks = generate };
        using var dir = new EcsFixtures.TempDir();
        var services = await generator.GenerateAsync(EcsFixtures.SingleService("api").WithProbes("api", probes), config, cfg, TestContext.Current.CancellationToken);
        var path = await generator.WriteTaskDefinitionAsync(services[0], config, cfg, dir.Path, TestContext.Current.CancellationToken);
        return JsonDocument.Parse(await System.IO.File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).RootElement.GetProperty("containerDefinitions")[0];
    }

    [Fact]
    public async Task TurnedOn_LivenessIsTheCheck_WithinEcsLimits()
    {
        var check = (await ContainerAsync(true, Probes.Startup() with { FailureThreshold = 500 }, Probes.Readiness(),
            Probes.Liveness() with { PeriodSeconds = 2, TimeoutSeconds = 1, FailureThreshold = 40 })).GetProperty("healthCheck");

        check.GetProperty("command")[0].GetString().ShouldBe("CMD-SHELL");
        check.GetProperty("command")[1].GetString()!.ShouldContain("http://127.0.0.1:8080/alive");
        (check.GetProperty("interval").GetInt32(), check.GetProperty("timeout").GetInt32(), check.GetProperty("retries").GetInt32(),
            check.GetProperty("startPeriod").GetInt32()).ShouldBe((5, 2, 10, 300));
    }

    [Fact]
    public async Task ByDefault_ThereIsNoCheck()
        => (await ContainerAsync(false, Probes.Liveness())).TryGetProperty("healthCheck", out _).ShouldBeFalse();
}
