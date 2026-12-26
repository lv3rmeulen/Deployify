using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

public sealed class HelmStrategyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RolloutStrategy Strategy(RolloutStrategyKind kind)
        => RolloutStrategies.For(new EnvironmentConfig { Rollout = new RolloutConfig { Strategy = kind } }, "api");

    [Fact]
    public async Task Canary_IsSupported_BlueGreenIsNot()
    {
        var target = new HelmDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, new FakeProcessRunner());

        (await target.GetStrategyUnsupportedReasonAsync(new AspireManifest(), new EnvironmentConfig(), "api",
            Strategy(RolloutStrategyKind.Canary), Ct)).ShouldBeNull();
        (await target.GetStrategyUnsupportedReasonAsync(new AspireManifest(), new EnvironmentConfig(), "api",
            Strategy(RolloutStrategyKind.BlueGreen), Ct))!.ShouldContain("Use Canary");
        target.Precision.ShouldBe(TrafficPrecision.Instances);
    }

    [Theory]
    [InlineData(SecretBackendType.Inline)]
    [InlineData(SecretBackendType.KubernetesSecret)]
    public async Task ACanary_ReadsTheNewSecrets_FromItsOwnCopy_AndTheRunningPodsKeepTheirs(SecretBackendType backend)
    {
        // An Inline Secret is in the chart, so the running pods would only see new values at promotion;
        // the canary must run with them, from a copy, and an aborted canary leave the service's own Secret alone.
        var config = Fixtures.Config();
        config.Secrets.Backend = backend;
        config.Parameters["pg-password"] = "a-new-password";
        var fake = new FakeProcessRunner()
            .When(["get", "deployment", "pg"], new ProcessResult(0,
                """{"metadata":{"name":"pg","generation":4},"spec":{"replicas":2},"status":{"observedGeneration":4}}""", ""))
            .When(["get", "service", "pg"], new ProcessResult(0, """{"spec":{"selector":{"app":"pg"}}}""", ""));
        var target = new HelmDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

        var started = await target.StartCandidateAsync(Fixtures.ManifestWithSecret(), config, "out", "pg",
            Strategy(RolloutStrategyKind.Canary), new ServiceSnapshot { ServiceName = "pg", Existed = true, Revision = "3" }, Ct);

        started.Success.ShouldBeTrue(started.Error);
        var applied = fake.Calls.Where(c => c.Args.Contains("apply") && c.Stdin is not null)
            .Select(c => c.Stdin!.ReplaceLineEndings("\n")).ToArray();
        var copy = applied.Single(y => y.Contains("pg-secrets-candidate") && !y.Contains("kind: Deployment"));
        copy.ShouldContain(System.Convert.ToBase64String("a-new-password"u8.ToArray()));
        applied.ShouldNotContain(y => y.Contains("\"name\":\"pg-secrets\"") || y.Contains("name: pg-secrets\n"),
            "the running pods' Secret is written at promotion, by helm upgrade or out of band");
        var canary = applied.Single(y => y.Contains("kind: Deployment"));
        canary.ShouldContain("name: pg-secrets-candidate");
        canary.ShouldNotContain("name: pg-secrets\n");
        fake.Calls.ShouldNotContain(c => c.FileName == "helm" && c.Args.Contains("upgrade"));
    }
}
