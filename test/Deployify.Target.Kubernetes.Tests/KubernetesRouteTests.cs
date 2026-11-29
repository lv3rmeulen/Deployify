using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>kubernetes.routes and kubernetes.restrictedPodSecurity, which the OpenShift target turns on.</summary>
public sealed class KubernetesRouteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesDeploymentTarget Target(FakeProcessRunner? kubectl = null)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = kubectl ?? new FakeProcessRunner() };

    private static EnvironmentConfig Config(object kubernetes) => new()
    {
        Target = DeploymentTargetType.Kubernetes,
        ContainerRegistry = "registry.example.com/shop",
        TargetConfig = new Dictionary<string, object?> { ["kubernetes"] = JsonSerializer.SerializeToElement(kubernetes) }
    };

    [Fact]
    public async Task Routes_ReplaceTheIngress_AndUseTheIngressDomainWhenTheyHaveNone()
    {
        using var dir = new TempDir();
        var manifest = Fixtures.SingleService("api", external: true);

        await Target().GenerateAsync(manifest, Config(new { namespacePrefix = "shop", ingressBaseDomain = "example.com", routes = new { } }), dir.Path, Ct);

        File.Exists(Path.Combine(dir.Path, "api", "ingress.yaml")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(dir.Path, "api", "route.yaml")).ShouldContain("host: \"api.example.com\"");
    }

    [Fact]
    public async Task SwitchingToRoutes_RemovesTheIngressFileLeftInTheOutputFolder()
    {
        using var dir = new TempDir();
        var manifest = Fixtures.SingleService("api", external: true);
        var target = Target();

        await target.GenerateAsync(manifest, Config(new { namespacePrefix = "shop", ingressBaseDomain = "example.com" }), dir.Path, Ct);
        File.Exists(Path.Combine(dir.Path, "api", "ingress.yaml")).ShouldBeTrue();
        await target.GenerateAsync(manifest, Config(new { namespacePrefix = "shop", routes = new { } }), dir.Path, Ct);

        File.Exists(Path.Combine(dir.Path, "api", "ingress.yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(dir.Path, "api", "route.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task WithoutTheSettings_NothingChanges_AndTheStateFileGetsNoNewKeys()
    {
        using var dir = new TempDir();

        await Target().GenerateAsync(Fixtures.SingleService("api", external: true),
            Config(new { namespacePrefix = "shop", ingressBaseDomain = "example.com" }), dir.Path, Ct);

        File.Exists(Path.Combine(dir.Path, "api", "route.yaml")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(dir.Path, "api", "deployment.yaml")).ShouldNotContain("securityContext");
        var json = JsonSerializer.Serialize(new KubernetesTargetConfig(), TargetConfigJsonOptions.Default);
        json.ShouldNotContain("Routes");
        json.ShouldNotContain("RestrictedPodSecurity");
    }

    [Theory]
    [InlineData(0, "{}", true)]
    [InlineData(1, "Error from server (NotFound): the server could not find the requested resource", false)]
    public async Task ServesApi_TellsAMissingApiGroupFromAWorkingCluster(int exitCode, string output, bool expected)
    {
        var kubectl = new FakeProcessRunner().When(["get", "--raw", "/apis/route.openshift.io/v1"],
            new ProcessResult(exitCode, exitCode == 0 ? output : "", exitCode == 0 ? "" : output));

        var serves = await new KubectlRunner(new KubernetesTargetConfig(), NullLogger.Instance, kubectl)
            .ServesApiAsync("route.openshift.io/v1", Ct);

        serves.ShouldBe(expected);
    }

    [Fact]
    public async Task ServesApi_Throws_WhenTheClusterCantBeReached()
    {
        var kubectl = new FakeProcessRunner().When(["get", "--raw"], new ProcessResult(1, "", "Unable to connect to the server"));

        await Should.ThrowAsync<System.InvalidOperationException>(() =>
            new KubectlRunner(new KubernetesTargetConfig(), NullLogger.Instance, kubectl).ServesApiAsync("route.openshift.io/v1", Ct));
    }
}
