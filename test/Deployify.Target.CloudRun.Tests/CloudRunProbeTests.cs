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

namespace Deployify.Target.CloudRun.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> in the Cloud Run service spec.</summary>
public sealed class CloudRunProbeTests
{
    private static async Task<JsonObject> ContainerAsync(AspireManifest manifest)
    {
        var config = Fixtures.Config();
        var cfg = CloudRunDeploymentTarget.GetConfig(config);
        var service = (await new CloudRunManifestGenerator().GenerateAsync(manifest, config, cfg, "123456", TestContext.Current.CancellationToken))
            .Single(s => s.Name == "web");
        return CloudRunManifestGenerator.BuildSpec(service, cfg, "x")["spec"]!["template"]!["spec"]!["containers"]![0]!.AsObject();
    }

    [Fact]
    public async Task EachProbe_IsWritten_WithWhatCloudRunTakes()
    {
        var container = await ContainerAsync(Fixtures.Manifest().WithProbes("web",
            Probes.Startup() with { InitialDelaySeconds = 7 }, Probes.Readiness() with { InitialDelaySeconds = 7 }, Probes.Liveness()));

        container["startupProbe"]!.ToJsonString().ShouldBe(
            """{"httpGet":{"path":"/started","port":8081},"periodSeconds":5,"timeoutSeconds":1,"failureThreshold":20,"initialDelaySeconds":7}""");
        container["readinessProbe"]!.ToJsonString().ShouldBe(
            """{"httpGet":{"path":"/health","port":8081},"periodSeconds":5,"timeoutSeconds":1,"failureThreshold":4,"successThreshold":2}""");
        container["livenessProbe"]!["httpGet"]!["path"]!.GetValue<string>().ShouldBe("/alive");
    }

    [Fact]
    public async Task ATimeoutLongerThanThePeriod_StretchesThePeriod()
        => (await ContainerAsync(Fixtures.Manifest().WithProbes("web", Probes.Readiness() with { TimeoutSeconds = 30 })))
            ["readinessProbe"]!["periodSeconds"]!.GetValue<int>().ShouldBe(30);

    [Fact]
    public async Task AStartupProbeLongerThanCloudRunAllows_StopsThePlan()
        => (await Should.ThrowAsync<InvalidOperationException>(() => ContainerAsync(
            Fixtures.Manifest().WithProbes("web", Probes.Startup() with { FailureThreshold = 121 })))).Message.ShouldContain("605 seconds");

    [Fact]
    public async Task AnotherPort_IsLeftOut()
    {
        var manifest = Fixtures.Manifest().WithProbes("web", Probes.Readiness(endpoint: "admin"));
        manifest.Resources["web"].Bindings!["admin"] = new AspireBinding { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 9090 };

        (await ContainerAsync(manifest)).ContainsKey("readinessProbe").ShouldBeFalse();
    }
}
