using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>Names kubectl would reject fail at generation, all of them at once, before anything is applied.</summary>
public sealed class KubernetesNamesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesTargetConfig Cfg(string prefix = "shop") => new() { NamespacePrefix = prefix };

    private static void Check(params string[] services) => Check(new EnvironmentConfig(), Cfg(), services);

    private static void Check(EnvironmentConfig config, KubernetesTargetConfig cfg, params string[] services)
        => KubernetesNames.Check(config, cfg, services);

    [Theory]
    [InlineData("api")]
    [InlineData("api-service")]
    [InlineData("web2")]
    public void ValidNames_Pass(string name) => Check(name);

    [Theory]
    [InlineData("ApiService")]
    [InlineData("api_service")]
    [InlineData("1api")]
    [InlineData("api-")]
    [InlineData("api.v2")]
    public void NamesKubernetesRejects_FailWithTheName(string name)
    {
        var ex = Should.Throw<InvalidOperationException>(() => Check(name));

        ex.Message.ShouldContain($"'{name}' isn't a valid Kubernetes name");
        ex.Message.ShouldContain("Rename the resource in the AppHost");
    }

    [Fact]
    public void EveryProblem_IsReported_InOneError()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Check("ApiService", "ok", "worker_1"));

        ex.Message.ShouldContain("'ApiService'");
        ex.Message.ShouldContain("'worker_1'");
        ex.Message.ShouldNotContain("'ok'");
    }

    [Fact]
    public void ANamespaceOver63Characters_Fails()
    {
        var name = new string('a', 60); // shop-aaa… is 65

        var ex = Should.Throw<InvalidOperationException>(() => Check(name));

        ex.Message.ShouldContain("which is 65 characters; Kubernetes allows 63");
    }

    [Fact]
    public void ACanaryOrBlueGreenService_LeavesRoomForItsCandidateSuffix()
    {
        var name = new string('a', 56); // fits its namespace with prefix "s", not "-preview" in a label
        var canary = new EnvironmentConfig { Rollout = new RolloutConfig { Strategy = RolloutStrategyKind.Canary } };

        Check(new EnvironmentConfig(), Cfg("s"), name);
        var ex = Should.Throw<InvalidOperationException>(() => Check(canary, Cfg("s"), name));

        ex.Message.ShouldContain("at most 55");
    }

    [Theory]
    [InlineData("Shop")]
    [InlineData("shop_prod")]
    [InlineData("-shop")]
    public void ANamespacePrefixKubernetesRejects_Fails(string prefix)
    {
        var ex = Should.Throw<InvalidOperationException>(() => Check(new EnvironmentConfig(), Cfg(prefix), "api"));

        ex.Message.ShouldContain($"kubernetes.namespacePrefix '{prefix}'");
    }

    [Fact]
    public async Task Generate_RefusesAnInvalidName_BeforeWritingAnything()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => new KubernetesManifestGenerator()
            .GenerateAsync(Fixtures.SingleService("ApiService", "project.v0", 8080), Fixtures.KubernetesConfig(), Cfg(), Ct));

        ex.Message.ShouldContain("'ApiService'");
    }

    [Fact]
    public async Task TheHostSuffix_FollowsTheServiceName_InIngressAndRouteHosts()
    {
        var ingress = new KubernetesTargetConfig
        {
            NamespacePrefix = "pr-42-shop", GenerateIngress = true, IngressBaseDomain = "example.com", IngressHostSuffix = "-pr-42"
        };
        var route = new KubernetesTargetConfig
        {
            NamespacePrefix = "pr-42-shop", IngressHostSuffix = "-pr-42", Routes = new KubernetesRouteConfig { BaseDomain = "apps.example.com" }
        };
        var manifest = Fixtures.SingleService("api", "project.v0", 8080, external: true);

        (await new KubernetesManifestGenerator().GenerateAsync(manifest, Fixtures.KubernetesConfig(), ingress, Ct)).Single().IngressHost
            .ShouldBe("api-pr-42.example.com");
        (await new KubernetesManifestGenerator().GenerateAsync(manifest, Fixtures.KubernetesConfig(), route, Ct)).Single().RouteHost
            .ShouldBe("api-pr-42.apps.example.com");
    }

    [Theory]
    [InlineData("pr-42")]
    [InlineData("-PR-42")]
    [InlineData("-pr-")]
    public void AHostSuffixThatCantBeInAHost_Fails(string suffix)
    {
        var cfg = Cfg();
        cfg.IngressHostSuffix = suffix;

        Should.Throw<InvalidOperationException>(() => Check(new EnvironmentConfig(), cfg, "api"))
            .Message.ShouldContain($"kubernetes.ingressHostSuffix '{suffix}'");
    }

    [Fact]
    public void AHostLabelOver63Characters_FailsOnlyWhenAHostIsGenerated()
    {
        var name = new string('a', 50);
        var cfg = Cfg("s");
        cfg.IngressHostSuffix = "-pr-1234-preview";

        Check(new EnvironmentConfig(), cfg, name);
        cfg.IngressBaseDomain = "example.com";
        Should.Throw<InvalidOperationException>(() => Check(new EnvironmentConfig(), cfg, name))
            .Message.ShouldContain("whose first part is 66 characters");
    }

    // ── Hosts OpenShift makes up: {route}-{namespace}.{apps domain} ───────────

    private static KubernetesTargetConfig OpenShift(string prefix = "shop") => new() { NamespacePrefix = prefix, Routes = new() };

    [Fact]
    public void AnOpenShiftHostTooLongForDns_Fails_AndSaysWhatToShorten()
    {
        // {name}-{prefix}-{name}: exactly 63 characters with prefix contoso-staging, 66 with contoso-staging-eu.
        const string name = "notification-dispatcher";
        KubernetesNames.Check(new EnvironmentConfig(), OpenShift("contoso-staging"), [name], [name]);
        var cfg = OpenShift("contoso-staging-eu");

        var ex = Should.Throw<InvalidOperationException>(() => KubernetesNames.Check(new EnvironmentConfig(), cfg, [name], [name]));

        var generated = $"{name}-contoso-staging-eu-{name}";
        ex.Message.ShouldContain($"OpenShift makes up, {generated}.<apps domain>");
        ex.Message.ShouldContain($"whose first part is {generated.Length} characters");
        generated.Length.ShouldBe(66);
        ex.Message.ShouldContain("routes.baseDomain (the host is then notification-dispatcher.<domain>)");
        ex.Message.ShouldContain("at least 3 characters shorter than 'contoso-staging-eu'");
    }

    [Fact]
    public void AnOpenShiftHostTooLongForDns_WhenNoPrefixIsShortEnough_SaysOnlyWhatWouldWork()
    {
        var name = new string('a', 31); // aaa…-s-aaa…: 31 + 1 + 1 + 1 + 31 = 65, and the prefix is one character
        var ex = Should.Throw<InvalidOperationException>(() =>
            KubernetesNames.Check(new EnvironmentConfig(), OpenShift("s"), [name], [name]));

        ex.Message.ShouldContain("whose first part is 65 characters");
        ex.Message.ShouldNotContain("namespacePrefix");
        ex.Message.ShouldContain("or shorten the resource name");
    }

    [Fact]
    public void ALongOpenShiftHost_IsOnlyAProblem_ForAServiceThatGetsARoute_AndWithoutADomain()
    {
        const string name = "notification-dispatcher";
        var cfg = OpenShift("contoso-staging-eu");

        KubernetesNames.Check(new EnvironmentConfig(), cfg, [name], []);                       // no external HTTP endpoint
        KubernetesNames.Check(new EnvironmentConfig(), Cfg("contoso-staging-eu"), [name], [name]); // Ingresses, not Routes
        cfg.Routes!.BaseDomain = "apps.example.com";
        KubernetesNames.Check(new EnvironmentConfig(), cfg, [name], [name]);                   // Deployify sets the host
        cfg.Routes.BaseDomain = null;
        cfg.Routes.Enabled = false;
        KubernetesNames.Check(new EnvironmentConfig(), cfg, [name], [name]);                   // Routes turned off
    }

    // ── Port names ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("http", "http")]
    [InlineData("HTTPS", "https")]
    [InlineData("my__port", "my-port")]
    [InlineData("8080", "p-8080")]
    [InlineData("--", "port")]
    [InlineData("internal-grpc-endpoint", "internal-grpc-e")]
    public void PortNames_AreWhatKubernetesAccepts(string endpoint, string expected)
        => KubernetesNames.PortName(endpoint, new HashSet<string>()).ShouldBe(expected);

    [Fact]
    public void PortNames_ThatWouldClash_AreMadeUnique()
    {
        var taken = new HashSet<string>();

        var first = KubernetesNames.PortName("internal-grpc-endpoint-a", taken);
        var second = KubernetesNames.PortName("internal-grpc-endpoint-b", taken);

        first.ShouldBe("internal-grpc-e");
        second.ShouldBe("internal-grpc-2");
        second.Length.ShouldBeLessThanOrEqualTo(15);
    }
}
