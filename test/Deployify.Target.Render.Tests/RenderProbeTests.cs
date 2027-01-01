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

namespace Deployify.Target.Render.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as Render's one health check, which also restarts the service.</summary>
public sealed class RenderProbeTests
{
    private static async Task<(string? Path, IReadOnlyList<string> Warnings)> PathAsync(string name, ResourceProbe[] probes, string? path = null)
    {
        var config = RenderFixtures.Config(c => c.Services[name] = new RenderServiceConfig { HealthCheckPath = path });
        var render = await new RenderGenerator().GenerateAsync(RenderFixtures.ShopManifest().WithProbes(name, probes), config,
            RenderTargetConfig.From(config), null, _ => null, TestContext.Current.CancellationToken);
        return (render.Services.Single(s => s.Resource == name).HealthCheckPath, [.. render.Warnings.Where(w => w.Contains("probe"))]);
    }

    [Fact]
    public async Task Liveness_ComesFirst_SinceAFailingCheckRestartsTheService()
    {
        var (path, warnings) = await PathAsync("api", [Probes.Readiness(), Probes.Liveness(), Probes.Startup()]);

        path.ShouldBe("/alive");
        warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyReadiness_IsUsed_WithAWarning()
    {
        var (path, warnings) = await PathAsync("api", [Probes.Readiness()]);

        path.ShouldBe("/health");
        warnings.ShouldHaveSingleItem().ShouldContain("restarts");
    }

    [Theory]
    [InlineData("/mine", "/mine")]
    [InlineData("", null)]
    public async Task TheEnvironmentsPath_Wins(string path, string? expected)
        => (await PathAsync("api", [Probes.Liveness()], path)).Path.ShouldBe(expected);

    [Fact]
    public async Task APrivateService_HasNoHttpCheck_AndSaysSo()
    {
        var (path, warnings) = await PathAsync("catalog", [Probes.Liveness()]);

        path.ShouldBeNull();
        warnings.ShouldHaveSingleItem().ShouldContain("left out");
    }
}
