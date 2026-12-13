using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// On Flux, a service under Flagger counts as healthy only once Flagger has promoted the version
/// the deploy committed: the Kustomization's Ready condition says nothing about the analysis.
/// </summary>
public sealed class FlaggerStatusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static string Canary(string phase, string spec, string? message = null) => $$"""
        {
          "status": {
            "phase": "{{phase}}",
            "lastAppliedSpec": "{{spec}}",
            "conditions": [ { "type": "Promoted", "status": "False", "message": "{{message ?? "x"}}" } ]
          }
        }
        """;

    private static FlaggerExpectation Changed(string? before = "old") => new(before, ExpectsNewAnalysis: true, TimeSpan.FromMinutes(2));

    [Fact]
    public void BeforeFlaggerTakesUpTheNewVersion_ItsLastResultDoesntCount()
    {
        var expected = Changed();

        FlaggerStatus.Evaluate(Canary("Succeeded", "old"), expected, Now).State.ShouldBe(HealthState.Progressing);
        FlaggerStatus.Evaluate(Canary("Failed", "old"), expected, Now.AddMinutes(1)).State.ShouldBe(HealthState.Progressing);
    }

    [Fact]
    public void AfterTheGrace_FlaggerIsTakenToHaveSeenNothingToAnalyse()
    {
        // A change Flagger doesn't analyse (outside the pod template) never moves its lastAppliedSpec.
        var expected = Changed();

        FlaggerStatus.Evaluate(Canary("Succeeded", "old"), expected, Now).State.ShouldBe(HealthState.Progressing);
        FlaggerStatus.Evaluate(Canary("Succeeded", "old"), expected, Now.AddMinutes(3)).State.ShouldBe(HealthState.Healthy);
    }

    [Theory]
    [InlineData("Progressing", HealthState.Progressing)]
    [InlineData("Promoting", HealthState.Progressing)]
    [InlineData("Succeeded", HealthState.Healthy)]
    [InlineData("Failed", HealthState.Failed)]
    public void OnceFlaggerHasTheNewVersion_ItsPhaseDecides(string phase, HealthState expected)
        => FlaggerStatus.Evaluate(Canary(phase, "new"), Changed(), Now).State.ShouldBe(expected);

    [Fact]
    public void ARollback_SaysWhy()
        => FlaggerStatus.Evaluate(Canary("Failed", "new", "Canary analysis failed, Deployment scaled to zero."), Changed(), Now)
            .Detail!.ShouldContain("Canary analysis failed");

    [Theory]
    [InlineData("Initializing", HealthState.Progressing)]
    [InlineData("Initialized", HealthState.Healthy)]
    public void AFirstDeploy_IsHealthyOnceFlaggerInitializedThePrimary(string phase, HealthState expected)
        => FlaggerStatus.Evaluate(Canary(phase, "new"), Changed(before: null), Now).State.ShouldBe(expected);

    [Fact]
    public void NothingChanged_TheLastResultStands()
        => FlaggerStatus.Evaluate(Canary("Succeeded", "old"), new FlaggerExpectation("old", false, TimeSpan.FromMinutes(2)), Now)
            .State.ShouldBe(HealthState.Healthy);

    [Fact]
    public void NoCanaryYet_IsProgressing()
        => FlaggerStatus.Evaluate(null, Changed(), Now).State.ShouldBe(HealthState.Progressing);

    [Fact]
    public async Task Wait_OnFlux_ReportsAFailedCanary_ThoughTheKustomizationIsReady()
    {
        var canaryReads = 0;
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains(FluxManifests.KustomizationResource),
                _ => new ProcessResult(0, $$"""
                    {
                      "status": {
                        "lastAppliedRevision": "main@sha1:{{Fixtures.Commit}}",
                        "lastAttemptedRevision": "main@sha1:{{Fixtures.Commit}}",
                        "conditions": [ { "type": "Ready", "status": "True", "reason": "ReconciliationSucceeded" } ]
                      }
                    }
                    """, ""))
            // Before the commit Flagger reports the last release; after it, the new one rolled back.
            .When(s => s.Args.Contains("get") && s.Args.Contains(FlaggerStatus.Resource), _ => new ProcessResult(0,
                ++canaryReads == 1 ? Canary("Succeeded", "old") : Canary("Failed", "new", "Halt advancement, error rate 12%"), ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 5 },
            controller: new { flagger = new { provider = "nginx" } });
        config.ServiceOverrides["api"] = new ServiceOverride
        {
            Rollout = new RolloutConfig
            {
                Strategy = RolloutStrategyKind.Canary,
                Canary = new CanaryConfig { Steps = [new() { Weight = 20, Pause = "1m" }, new() { Weight = 50, Pause = "1m" }] }
            }
        };
        var target = Fixtures.Flux(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var api = results.Single(r => r.ServiceName == "api");
        api.Success.ShouldBeFalse();
        api.Error!.ShouldContain("Halt advancement");
        results.Single(r => r.ServiceName == "worker").Success.ShouldBeTrue(); // no strategy: the Kustomization decides
    }
}
