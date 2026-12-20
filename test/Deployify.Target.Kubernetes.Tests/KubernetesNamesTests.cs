using System;
using System.Collections.Generic;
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
