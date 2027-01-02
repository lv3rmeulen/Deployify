using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

public sealed class DashboardTelemetryTests
{
    private const string Endpoint = "http://{aspire-dashboard.bindings.otlp.host}:{aspire-dashboard.bindings.otlp.port}";

    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new() { Type = "project.v1", Path = "Api/Api.csproj", Env = new() { ["A"] = "1" } },
            ["node"] = new() { Type = "container.v1", Image = "example/node:1" },
            ["cache"] = new() { Type = "container.v0", Image = "redis:8" }
        }
    };

    private static EnvironmentConfig Config(DeploymentTargetType? target = null, bool dashboard = true)
        => new() { Target = target ?? DeploymentTargetType.Compose, DeployDashboard = dashboard };

    private static AspireManifest Apply(AspireManifest manifest, EnvironmentConfig config)
        => manifest.WithDashboardIfEnabled(config).WithDashboardTelemetry(config);

    private static AspireManifest WithOtlp(AspireManifest manifest, string resource, string protocol)
    {
        (manifest.Resources[resource].Annotations ??= [])[TargetSettings.Annotation(DashboardTelemetry.ManifestKey)] = $"\"{protocol}\"";
        return manifest;
    }

    [Fact]
    public void Projects_SendTelemetryToTheDashboard()
    {
        var env = Apply(Manifest(), Config()).Resources["api"].Env!;

        env["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe(Endpoint);
        env["OTEL_EXPORTER_OTLP_PROTOCOL"].ShouldBe("grpc");
        env["OTEL_SERVICE_NAME"].ShouldBe("api");
        env["A"].ShouldBe("1");
    }

    [Fact]
    public void Containers_SendTelemetry_OnlyWithAnOtlpExporter()
    {
        var resources = Apply(WithOtlp(Manifest(), "node", "grpc"), Config()).Resources;

        resources["node"].Env!["OTEL_EXPORTER_OTLP_ENDPOINT"].ShouldBe(Endpoint);
        resources["cache"].Env.ShouldBeNull();
        resources[AspireDashboard.ResourceName].Env!.Keys.ShouldNotContain("OTEL_EXPORTER_OTLP_ENDPOINT");
    }

    [Fact]
    public void AResourceThatNeedsHttp_IsLeftAlone()
        => Apply(WithOtlp(Manifest(), "api", "http"), Config()).Resources["api"].Env!.Keys.ShouldBe(["A"]);

    [Fact]
    public void AnEndpointFromTheAppHost_Wins()
    {
        var manifest = Manifest();
        manifest.Resources["api"].Env!["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4318";

        Apply(manifest, Config()).Resources["api"].Env!.ShouldBe(
            new Dictionary<string, string> { ["A"] = "1", ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4318" }, ignoreOrder: true);
    }

    [Fact]
    public void AnEndpointFromTheServiceOverrides_Wins()
    {
        var config = Config();
        config.ServiceOverrides["api"] = new ServiceOverride { Env = { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4318" } };

        Apply(Manifest(), config).Resources["api"].Env!.Keys.ToArray().ShouldBe(["A"], customMessage: "the collector may not speak gRPC");
    }

    [Fact]
    public void AServiceNameFromTheAppHost_IsKept()
    {
        var manifest = Manifest();
        manifest.Resources["api"].Env!["OTEL_SERVICE_NAME"] = "shop-api";

        Apply(manifest, Config()).Resources["api"].Env!["OTEL_SERVICE_NAME"].ShouldBe("shop-api");
    }

    [Fact]
    public void WithoutTheDashboard_NothingChanges()
        => Apply(Manifest(), Config(dashboard: false)).Resources["api"].Env!.Keys.ShouldBe(["A"]);

    [Theory]
    [InlineData("Compose", true)]
    [InlineData("Kubernetes", true)]
    [InlineData("Helm", true)]
    [InlineData("ArgoCd", true)]
    [InlineData("Flux", true)]
    [InlineData("OvhCloud", true)]
    [InlineData("OpenShift", true)]
    [InlineData("NomadConsul", true)]
    [InlineData("AzureContainerApps", true)]
    [InlineData("Nomad", false)]
    [InlineData("AwsEcs", false)]
    [InlineData("CloudRun", false)]
    [InlineData("Iis", false)]
    [InlineData("Host", false)]
    public void OnlyTargetsWhereServicesReachThePort_GetTheVariables(string target, bool expected)
    {
        var type = DeploymentTargetType.BuiltIn.Single(t => t.Value == target);

        Apply(Manifest(), Config(type)).Resources["api"].Env!.ContainsKey("OTEL_EXPORTER_OTLP_ENDPOINT").ShouldBe(expected);
    }

    [Fact]
    public void TheDashboard_IsAReferenceOfTheServices()
        => Apply(Manifest(), Config()).WithInferredReferences().Resources["api"].References!
            .Select(r => r.Name).ShouldBe([AspireDashboard.ResourceName], customMessage: "the mesh needs an upstream for it");
}
