using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>
/// routes and restrictedPodSecurity can be set under kubernetes, as on the Kubernetes target, or under
/// openshift: set in one place, that's used; set in both, they must agree.
/// </summary>
public sealed class OpenShiftKubernetesSettingsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesTargetConfig Effective(EnvironmentConfig config)
        => KubernetesDeploymentTarget.GetConfig(OpenShiftDeploymentTarget.Prepare(config));

    private static async Task<TempDir> GenerateAsync(EnvironmentConfig config)
    {
        var dir = new TempDir();
        await new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), new CapturingLoggers(), new FakeProcessRunner())
            .GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        return dir;
    }

    [Fact]
    public void SetNowhere_BothAreOn()
    {
        var kubernetes = Effective(Fixtures.Config());

        kubernetes.Routes.ShouldNotBeNull().Enabled.ShouldBeTrue();
        kubernetes.RestrictedPodSecurity.ShouldBe(true);
    }

    [Fact]
    public async Task RouteSettingsInTheKubernetesSection_AreUsed_WhenOpenShiftLeavesThemOut()
    {
        // As an environment moved over from the Kubernetes target would have them.
        var config = Fixtures.Config(kubernetes: new
        {
            namespacePrefix = "shop",
            routes = new { baseDomain = "apps.k.example.com", termination = "none" }
        });

        using var dir = await GenerateAsync(config);

        var route = File.ReadAllText(dir.File("api", "route.yaml"));
        route.ShouldContain("host: \"api.apps.k.example.com\"");
        route.ShouldNotContain("tls:");
    }

    [Fact]
    public async Task RoutesTurnedOffInTheKubernetesSection_GiveIngresses()
    {
        var config = Fixtures.Config(kubernetes: new
        {
            namespacePrefix = "shop",
            ingressBaseDomain = "example.com",
            routes = new { enabled = false }
        });

        using var dir = await GenerateAsync(config);

        File.Exists(dir.File("api", "route.yaml")).ShouldBeFalse();
        File.Exists(dir.File("api", "ingress.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task RestrictedPodsTurnedOffInTheKubernetesSection_StayOff()
    {
        var config = Fixtures.Config(kubernetes: new { namespacePrefix = "shop", restrictedPodSecurity = false });

        using var dir = await GenerateAsync(config);

        Effective(config).RestrictedPodSecurity.ShouldBe(false);
        File.ReadAllText(dir.File("api", "deployment.yaml")).ShouldNotContain("runAsNonRoot");
    }

    [Fact]
    public void TheSameSettingInBothSections_IsFine()
    {
        var config = Fixtures.Config(
            new { routes = new { baseDomain = "apps.example.com" }, restrictedPodSecurity = true },
            new { namespacePrefix = "shop", routes = new { baseDomain = "apps.example.com" }, restrictedPodSecurity = true });

        Effective(config).Routes!.BaseDomain.ShouldBe("apps.example.com");
    }

    [Theory]
    [InlineData("routes")]
    [InlineData("restrictedPodSecurity")]
    public void DifferentSettingsInBothSections_AreRefused_RatherThanOneQuietlyWinning(string setting)
    {
        var config = setting == "routes"
            ? Fixtures.Config(new { routes = new { termination = "reencrypt" } },
                new { namespacePrefix = "shop", routes = new { termination = "edge" } })
            : Fixtures.Config(new { restrictedPodSecurity = true },
                new { namespacePrefix = "shop", restrictedPodSecurity = false });

        var ex = Should.Throw<InvalidOperationException>(() => OpenShiftDeploymentTarget.Prepare(config));

        ex.Message.ShouldContain($"targetConfig.kubernetes.{setting} and targetConfig.openshift.{setting} are both set");
        ex.Message.ShouldContain($"remove targetConfig.kubernetes.{setting}");
    }

    public static TheoryData<string, string?> Environments => new()
    {
        { """{ "namespacePrefix": "shop" }""", null },
        { """{ "namespacePrefix": "shop", "routes": { "enabled": false }, "restrictedPodSecurity": false }""", null },
        { """{ "namespacePrefix": "shop", "routes": { "baseDomain": "k.example.com" } }""", null },
        { """{ "namespacePrefix": "shop" }""", """{ "routes": { "enabled": false }, "restrictedPodSecurity": false }""" },
        { """{ "namespacePrefix": "shop" }""", """{ "routes": { "termination": "reencrypt" } }""" }
    };

    [Theory]
    [MemberData(nameof(Environments))]
    public void PreparingAPreparedEnvironment_GivesTheSameSettings(string kubernetes, string? openshift)
    {
        var config = new EnvironmentConfig { Target = DeploymentTargetType.OpenShift };
        config.TargetConfig["kubernetes"] = JsonSerializer.Deserialize<JsonElement>(kubernetes);
        if (openshift is not null)
        {
            config.TargetConfig["openshift"] = JsonSerializer.Deserialize<JsonElement>(openshift);
        }

        var once = OpenShiftDeploymentTarget.Prepare(config);
        var twice = OpenShiftDeploymentTarget.Prepare(once);

        JsonSerializer.Serialize(KubernetesDeploymentTarget.GetConfig(twice))
            .ShouldBe(JsonSerializer.Serialize(KubernetesDeploymentTarget.GetConfig(once)));
    }
}
