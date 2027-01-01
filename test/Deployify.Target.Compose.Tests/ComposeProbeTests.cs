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

namespace Deployify.Target.Compose.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as a Compose healthcheck, which runs inside the container.</summary>
public sealed class ComposeProbeTests
{
    private static async Task<string> FileAsync(bool generate, params ResourceProbe[] probes)
    {
        var generator = new ComposeFileGenerator();
        var cfg = new ComposeTargetConfig { GenerateHealthChecks = generate };
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-tests-");
        try
        {
            var services = await generator.GenerateAsync(Fixtures.SingleService("api").WithProbes("api", probes), Fixtures.ComposeConfig(), cfg, TestContext.Current.CancellationToken);
            return await System.IO.File.ReadAllTextAsync(
                await generator.WriteServiceFileAsync(services[0], dir.FullName, cfg, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TurnedOn_ReadinessIsTheCheck_AndStartupItsStartPeriod()
    {
        var yaml = await FileAsync(true, Probes.Startup(), Probes.Readiness(), Probes.Liveness());

        yaml.ShouldContain("healthcheck:");
        yaml.ShouldContain("http://127.0.0.1:8080/health");
        yaml.ShouldContain("$$status", customMessage: "Compose would fill in a single $");
        yaml.ShouldContain("interval: 5s");
        yaml.ShouldContain("timeout: 1s");
        yaml.ShouldContain("retries: 4");
        yaml.ShouldContain("start_period: 100s");
    }

    [Fact]
    public async Task TurnedOnWithoutProbes_OrOff_ThereIsNoCheck()
    {
        (await FileAsync(true)).ShouldNotContain("healthcheck");
        (await FileAsync(false, Probes.Readiness())).ShouldNotContain("healthcheck");
    }
}
