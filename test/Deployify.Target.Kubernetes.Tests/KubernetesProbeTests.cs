using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// Liveness has its own path or stays TCP: the readiness path usually checks the app's
/// dependencies, and a failing liveness probe restarts the pod.
/// </summary>
public sealed class KubernetesProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The Deployment's liveness and readiness probes, each as its YAML block.</summary>
    private static async Task<(string Liveness, string Readiness)> ProbesAsync(KubernetesTargetConfig cfg)
    {
        using var dir = new TempDir();
        var generator = new KubernetesManifestGenerator();
        var svc = (await generator.GenerateAsync(Fixtures.SingleService("api", "project.v0", 8080), Fixtures.KubernetesConfig(), cfg, Ct)).Single();
        var files = await generator.WriteYamlAsync(svc, dir.Path, Ct);
        var yaml = (await File.ReadAllTextAsync(files.Single(f => f.EndsWith("deployment.yaml")), Ct)).ReplaceLineEndings("\n");
        return (Block(yaml, "livenessProbe:"), Block(yaml, "readinessProbe:"));
    }

    private static string Block(string yaml, string key)
    {
        var start = yaml.IndexOf(key, StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }

        var indent = start - yaml.LastIndexOf('\n', start) - 1;
        var lines = yaml[start..].Split('\n');
        return string.Join("\n", lines.Take(1).Concat(lines.Skip(1).TakeWhile(l => l.Length > indent && l[indent] == ' ')));
    }

    private static KubernetesTargetConfig Config(string type = "http", string? liveness = null) => new()
    {
        NamespacePrefix = "test", HealthCheckType = type, HealthCheckLivenessPath = liveness
    };

    [Fact]
    public async Task Http_ChecksReadinessOnTheHealthPath_AndLivenessOnThePortOnly()
    {
        var (liveness, readiness) = await ProbesAsync(Config());

        readiness.ShouldContain("httpGet:");
        readiness.ShouldContain("path: \"/health\"");
        liveness.ShouldContain("tcpSocket:");
        liveness.ShouldNotContain("httpGet", customMessage: "a dependency that is down must not restart every replica");
    }

    [Fact]
    public async Task Http_WithALivenessPath_ChecksEachOnItsOwnPath()
    {
        var (liveness, readiness) = await ProbesAsync(Config(liveness: "/alive"));

        liveness.ShouldContain("path: \"/alive\"");
        readiness.ShouldContain("path: \"/health\"");
    }

    [Fact]
    public async Task Tcp_IsUnchanged_AndIgnoresALivenessPath()
    {
        var (liveness, readiness) = await ProbesAsync(Config("tcp", liveness: "/alive"));

        liveness.ShouldContain("tcpSocket:");
        readiness.ShouldContain("tcpSocket:");
    }

    [Fact]
    public async Task None_AddsNoProbes()
    {
        var (liveness, readiness) = await ProbesAsync(Config("none", liveness: "/alive"));

        liveness.ShouldBeEmpty();
        readiness.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("health", null)]
    [InlineData("/health", "alive")]
    public async Task APathWithoutALeadingSlash_IsAnError(string readiness, string? liveness)
    {
        var cfg = Config(liveness: liveness);
        cfg.HealthCheckPath = readiness;

        var ex = await Should.ThrowAsync<FormatException>(() => ProbesAsync(cfg));

        ex.Message.ShouldContain("must start with '/'");
    }
}
