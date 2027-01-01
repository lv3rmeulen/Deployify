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

namespace Deployify.Target.Host.Tests;

/// <summary>The health gate requests the path of the AppHost's <c>WithHttpProbe</c>.</summary>
public sealed class HostProbeTests
{
    private static async Task<HostService> ServiceAsync(string name, params ResourceProbe[] probes)
    {
        var config = Fixtures.Config();
        return (await new HostServiceGenerator().GenerateAsync(Fixtures.Manifest().WithProbes(name, probes), config,
            HostDeploymentTarget.GetConfig(config), ct: TestContext.Current.CancellationToken)).Single(s => s.Service == name);
    }

    [Fact]
    public async Task Readiness_IsWhatTheGateRequests_OnTheHttpPort()
    {
        var service = await ServiceAsync("api", Probes.Liveness(), Probes.Readiness(endpoint: "https"));

        (service.HealthPath, service.HealthPort).ShouldBe(("/health", 5100));
        JsonSerializer.Serialize(service, HostServiceGenerator.JsonOptions).ShouldContain("\"healthPath\": \"/health\"");
    }

    [Fact]
    public async Task WithoutProbes_TheEnvironmentsPathStays()
    {
        var service = await ServiceAsync("api");

        service.HealthPath.ShouldBeNull();
        JsonSerializer.Serialize(service, HostServiceGenerator.JsonOptions).ShouldNotContain("health");
    }
}
