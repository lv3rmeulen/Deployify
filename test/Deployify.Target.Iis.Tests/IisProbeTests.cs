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

using Deployify.Core.Processes;

namespace Deployify.Target.Iis.Tests;

/// <summary>The health gate requests the path of the AppHost's <c>WithHttpProbe</c>.</summary>
public sealed class IisProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, "/ready")]
    [InlineData(false, "/env")]
    public async Task Observe_RequestsTheProbesPath_OrTheEnvironments(bool probe, string expected)
    {
        var output = Fixtures.TempDir();
        Fixtures.FakePackage(output, "api");
        var manifest = Fixtures.Manifest();
        if (probe)
        {
            manifest.WithProbes("api", Probes.Liveness(), Probes.Readiness("/ready"));
        }

        var fake = Fixtures.Server()
            .When(spec => Fixtures.IsAction(spec, "Apply"), _ => new ProcessResult(0, "##deployify {\"changed\":true}", ""))
            .When(spec => Fixtures.IsAction(spec, "Health"), _ => new ProcessResult(0, "##deployify {\"state\":\"healthy\"}", ""));
        var target = Fixtures.Target(fake);
        var config = Fixtures.Config(i => i.HealthPath = "/env");

        var applied = await target.ApplyServiceAsync(manifest, config, output, "api", Ct);
        await target.ObserveAsync(config, "api", applied.Revision!, Ct);

        JsonDocument.Parse(Fixtures.Call(fake, "Health").Stdin!).RootElement.GetProperty("healthPath").GetString().ShouldBe(expected);
    }
}
