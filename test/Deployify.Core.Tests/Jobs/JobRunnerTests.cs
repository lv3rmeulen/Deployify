using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Deployify.Core.Tests.Rollouts;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Jobs;

public sealed class JobRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly RolloutOptions Fast = new()
    {
        HealthTimeout = TimeSpan.FromSeconds(5),
        PollInterval = TimeSpan.FromMilliseconds(1),
        ProbeTimeout = TimeSpan.FromSeconds(2),
        RequiredSuccesses = 1,
        RollbackTimeout = TimeSpan.FromSeconds(10)
    };

    private static (AspireManifest Manifest, JobPlan Plan) Loaded()
    {
        var config = new EnvironmentConfig();
        var manifest = JobPlanTests.Manifest().WithInferredReferences().WithJobs(config);
        return (manifest, JobPlan.Build(manifest, config));
    }

    /// <summary>A target that runs jobs and deploys single services, recording the order of everything.</summary>
    private static (IDeploymentTarget Target, List<string> Calls) Target(bool jobSucceeds = true)
    {
        var calls = new List<string>();
        var target = Substitute.For<IDeploymentTarget, IRolloutTarget, IJobTarget>();
        target.DisplayName.Returns("Fake");
        IReadOnlyList<ServiceExplanation> services =
            [.. new[] { "postgres", "api", "worker" }.Select(s => new ServiceExplanation { Name = s, ImageTag = "v1" })];
        target.ExplainAsync(default!, default!, default).ReturnsForAnyArgs(services);
        target.GetDependenciesAsync(default!, default!, default).ReturnsForAnyArgs(
            (IReadOnlyList<ServiceDependency>)[new ServiceDependency { From = "postgres", To = "api" }]);
        target.ApplyAsync(default!, default!, default!, default).ReturnsForAnyArgs(ci =>
        {
            calls.Add("apply all");
            var manifest = ci.Arg<AspireManifest>();
            return (IReadOnlyList<DeploymentResult>)[.. manifest.Resources.Where(r => r.Value.IsDeployable)
                .Select(r => new DeploymentResult { ServiceName = r.Key, Success = true })];
        });

        var rollout = (IRolloutTarget)target;
        rollout.CaptureAsync(default!, default!, default!, default).ReturnsForAnyArgs(ci =>
        {
            calls.Add($"capture {ci.ArgAt<string>(2)}");
            return new ServiceSnapshot { ServiceName = ci.ArgAt<string>(2), Existed = true, Revision = "1" };
        });
        rollout.ApplyServiceAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(ci =>
        {
            calls.Add($"apply {ci.ArgAt<string>(3)}");
            return new AppliedRevision { ServiceName = ci.ArgAt<string>(3), Success = true, Revision = "2" };
        });
        rollout.ObserveAsync(default!, default!, default!, default).ReturnsForAnyArgs(ci =>
        {
            calls.Add($"observe {ci.ArgAt<string>(1)}");
            return HealthObservation.Healthy();
        });
        rollout.GetUnavailableReasonAsync(default!, default).ReturnsForAnyArgs((string?)null);

        ((IJobTarget)target).RunJobAsync(default!, default).ReturnsForAnyArgs(ci =>
        {
            var request = ci.Arg<JobRunRequest>();
            calls.Add($"run {request.Job}");
            // The target sees the job as an ordinary workload, so its generator can produce it.
            request.Manifest.Resources[request.Job].IsDeployable.ShouldBeTrue();
            return jobSucceeds
                ? JobRunResult.Succeeded("migrations-1")
                : JobRunResult.Failed("exited with code 1", "migrations-1", "line 1\nrelation \"users\" already exists");
        });
        return (target, calls);
    }

    [Fact]
    public async Task WithoutJobs_ItIsTheTargetsOwnApply()
    {
        var (target, calls) = Target();

        var results = await JobRunner.ApplyAsync(target, new AspireManifest(), new EnvironmentConfig(), "out", JobPlan.Empty, ct: Ct);

        calls.ShouldBe(["apply all"]);
        results.ShouldBeEmpty();
    }

    [Fact]
    public async Task APlainApply_DeploysWhatTheJobNeeds_WaitsForIt_RunsTheJob_ThenDeploysTheRest()
    {
        var (manifest, plan) = Loaded();
        var (target, calls) = Target();
        var progress = new List<RolloutProgress>();

        var results = await JobRunner.ApplyAsync(target, manifest, new EnvironmentConfig(), "out", plan, progress.Add, Fast, Ct);

        calls.ShouldBe(["apply postgres", "observe postgres", "run migrations", "apply all"]);
        results.Select(r => r.ServiceName).ShouldBe(["migrations", "postgres", "api", "worker"]);
        results.ShouldAllBe(r => r.Success);
        results[0].DeploymentId.ShouldBe("job migrations-1");
        progress.ShouldContain(p => p.Service == "migrations" && p.Message.StartsWith("job completed"));
    }

    [Fact]
    public async Task AFailedJob_StopsTheApply_BeforeTheServicesThatComeAfterIt()
    {
        var (manifest, plan) = Loaded();
        var (target, calls) = Target(jobSucceeds: false);
        var progress = new List<RolloutProgress>();

        var results = await JobRunner.ApplyAsync(target, manifest, new EnvironmentConfig(), "out", plan, progress.Add, Fast, Ct);

        calls.ShouldNotContain("apply all");
        results.Single(r => r.ServiceName == "migrations").Error.ShouldBe("job failed: exited with code 1");
        // The end of its output is shown.
        progress.ShouldContain(p => p.Message == "| relation \"users\" already exists");
    }

    [Fact]
    public async Task ARollout_RunsTheJob_BetweenTheServicesItNeeds_AndTheRest()
    {
        var (manifest, plan) = Loaded();
        var (target, calls) = Target();
        using var dir = new TempDir();

        var result = await new RolloutEngine().RunAsync(new RolloutRequest
        {
            Target = target,
            Rollout = (IRolloutTarget)target,
            Manifest = manifest,
            Config = new EnvironmentConfig(),
            EnvironmentName = "prod",
            OutputDirectory = dir.Path,
            StateDirectory = dir.Path,
            Options = Fast,
            Jobs = plan
        }, Ct);

        result.Outcome.ShouldBe(RolloutOutcome.Succeeded);
        var run = calls.IndexOf("run migrations");
        run.ShouldBeGreaterThan(calls.IndexOf("observe postgres"));
        run.ShouldBeLessThan(calls.IndexOf("apply api"));
        run.ShouldBeLessThan(calls.IndexOf("apply worker"));
    }

    [Fact]
    public async Task AFailedJob_FailsTheRollout_AndRollsBackWhatItTouched()
    {
        var (manifest, plan) = Loaded();
        var (target, calls) = Target(jobSucceeds: false);
        using var dir = new TempDir();

        var result = await new RolloutEngine().RunAsync(new RolloutRequest
        {
            Target = target,
            Rollout = (IRolloutTarget)target,
            Manifest = manifest,
            Config = new EnvironmentConfig(),
            EnvironmentName = "prod",
            OutputDirectory = dir.Path,
            StateDirectory = dir.Path,
            Options = Fast,
            Jobs = plan
        }, Ct);

        result.Outcome.ShouldBe(RolloutOutcome.RolledBack);
        result.Reason!.ShouldContain("migrations: job failed: exited with code 1");
        calls.ShouldNotContain("apply api");
        await ((IRolloutTarget)target).ReceivedWithAnyArgs(1).RestoreAsync(default!, default!, Ct);
    }

    [Fact]
    public async Task ATargetThatCantRunJobs_IsRefusedBeforeAnythingChanges()
    {
        var (manifest, plan) = Loaded();
        var target = FakeRolloutTarget.Target(["postgres", "api"]);
        using var dir = new TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => new RolloutEngine().RunAsync(new RolloutRequest
        {
            Target = target,
            Rollout = new FakeRolloutTarget(),
            Manifest = manifest,
            Config = new EnvironmentConfig(),
            EnvironmentName = "prod",
            OutputDirectory = dir.Path,
            StateDirectory = dir.Path,
            Options = Fast,
            Jobs = plan
        }, Ct));

        ex.Message.ShouldContain("can't run run-once jobs");
    }
}
