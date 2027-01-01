using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Deployments;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Deployify.Core.Tests.Rollouts;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Jobs;

/// <summary>Jobs the platform starts at the times of a cron expression.</summary>
public sealed class ScheduledJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (AspireManifest Manifest, JobPlan Plan) Load(
        string? schedule = "0 3 * * *", string waits = "[]", EnvironmentConfig? config = null, string extraEnv = "")
    {
        var settings = schedule is null ? "" : $$""", "settings": { "schedule": { "cleanup": "{{schedule}}" } }""";
        var manifest = JsonSerializer.Deserialize<AspireManifest>($$"""
            {
              "resources": {
                "postgres": { "type": "container.v0", "image": "docker.io/library/postgres:17" },
                "cleanup": {
                  "type": "project.v1", "path": "../Cleanup/Cleanup.csproj", "env": { "DB": "{postgres.bindings.tcp.host}" },
                  "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http" } }
                },
                "api": { "type": "project.v1", "path": "../Api/Api.csproj", "env": { "DB": "{postgres.bindings.tcp.host}"{{extraEnv}} } },
                "deployify": { "type": "deployify.v0", "waits": {{waits}}{{settings}} }
              }
            }
            """, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        config ??= new EnvironmentConfig();
        var loaded = manifest.WithTargetSettings().WithInferredReferences().WithJobs(config);
        return (loaded, JobPlan.Build(loaded, config));
    }

    private static EnvironmentConfig Overrides(ServiceOverride cleanup) => new() { ServiceOverrides = { ["cleanup"] = cleanup } };

    [Fact]
    public void AScheduleInTheAppHost_MakesAScheduledJob_ThatTakesNoPartInTheOrder()
    {
        var (manifest, plan) = Load();

        manifest.Resources["cleanup"].IsDeployable.ShouldBeFalse();
        manifest.Resources["cleanup"].JobSchedule.ShouldBe("0 3 * * *");
        plan.Problems.ShouldBeEmpty();
        plan.HasJobs.ShouldBeFalse();
        plan.Prerequisites.ShouldBeEmpty();
        var job = plan.Scheduled.ShouldHaveSingleItem();
        (job.Name, job.Schedule, job.Timeout).ShouldBe(("cleanup", "0 3 * * *", TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void TheEnvironment_ChangesTheSchedule_AndTheTimeout()
    {
        var job = Load(config: Overrides(new ServiceOverride { Schedule = "*/5 * * * *", JobTimeoutSeconds = 60 })).Plan.Scheduled.Single();

        (job.Schedule, job.Timeout).ShouldBe(("*/5 * * * *", TimeSpan.FromMinutes(1)));
        Load(schedule: null, config: Overrides(new ServiceOverride { Schedule = "0 0 * * 1-5" })).Plan.Scheduled.ShouldHaveSingleItem();
    }

    [Fact]
    public void RunOnce_SaysOtherwise()
    {
        var onApply = Load(config: Overrides(new ServiceOverride { RunOnce = true })).Plan;
        var service = Load(config: Overrides(new ServiceOverride { RunOnce = false }));

        onApply.Jobs.ShouldHaveSingleItem().Schedule.ShouldBeNull();
        onApply.Scheduled.ShouldBeEmpty();
        service.Manifest.Resources["cleanup"].IsDeployable.ShouldBeTrue();
        service.Plan.Scheduled.ShouldBeEmpty();
    }

    [Fact]
    public void AManifestReadBackFromState_KeepsItsSchedule_AndCanLoseIt()
    {
        var (manifest, _) = Load();
        var back = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(manifest))!;

        back.WithJobs(new EnvironmentConfig()).Resources["cleanup"].JobSchedule.ShouldBe("0 3 * * *");
        back.WithJobs(Overrides(new ServiceOverride { RunOnce = true })).Resources["cleanup"].JobSchedule.ShouldBeNull();
    }

    [Fact]
    public void WhatCantWork_IsAProblem()
    {
        static string Error(JobPlan plan) => plan.Problems.ShouldHaveSingleItem().Message;

        Error(Load(waits: """[{ "resource": "api", "waitsFor": "cleanup", "type": "completion" }]""").Plan).ShouldContain("runs on a schedule");
        Error(Load(extraEnv: """, "CLEANUP": "{cleanup.bindings.http.url}" """).Plan).ShouldContain("is a scheduled job (WithDeployifySchedule");
        Error(Load(config: Overrides(new ServiceOverride { Schedule = "0 25 * * *" })).Plan).ShouldContain("'25' isn't a valid hour");
        Error(Load(config: Overrides(new ServiceOverride { Schedule = "0 3 * * *", RunOnce = true })).Plan).ShouldContain("both a schedule and runOnce");
    }

    [Theory]
    [InlineData("*/15 0-6,22 1,15 JAN-MAR mon", true)]
    [InlineData("59 23 31 12 6", true)]
    [InlineData("0 3 * *", false)]
    [InlineData("0 3 * * * *", false)]
    [InlineData("@daily", false)]
    [InlineData("60 * * * *", false)]
    [InlineData("0 6-2 * * *", false)]
    [InlineData("*/0 * * * *", false)]
    [InlineData("0 0 0 * *", false)]
    [InlineData("0 0 * FOO *", false)]
    [InlineData("0 0 , * *", false)]
    public void CronExpressions_AreChecked(string cron, bool valid) => (CronSchedule.Problem(cron) is null).ShouldBe(valid, CronSchedule.Problem(cron));

    private static (IDeploymentTarget Target, List<string> Calls) Target(bool healthy = true, bool deploys = true)
    {
        var calls = new List<string>();
        var target = Substitute.For<IDeploymentTarget, IRolloutTarget, IScheduledJobTarget>();
        target.DisplayName.Returns("Fake");
        target.ExplainAsync(default!, default!, default).ReturnsForAnyArgs(
            (IReadOnlyList<ServiceExplanation>)[new ServiceExplanation { Name = "postgres", ImageTag = "v1" }, new ServiceExplanation { Name = "api", ImageTag = "v1" }]);
        target.GetDependenciesAsync(default!, default!, default).ReturnsForAnyArgs((IReadOnlyList<ServiceDependency>)[]);
        target.ApplyAsync(default!, default!, default!, default).ReturnsForAnyArgs(_ =>
        {
            calls.Add("apply all");
            return (IReadOnlyList<DeploymentResult>)[new DeploymentResult { ServiceName = "api", Success = healthy }];
        });
        var rollout = (IRolloutTarget)target;
        rollout.CaptureAsync(default!, default!, default!, default).ReturnsForAnyArgs(
            ci => new ServiceSnapshot { ServiceName = ci.ArgAt<string>(2), Existed = true, Revision = "1" });
        rollout.ApplyServiceAsync(default!, default!, default!, default!, default).ReturnsForAnyArgs(ci =>
        {
            calls.Add($"apply {ci.ArgAt<string>(3)}");
            return new AppliedRevision { ServiceName = ci.ArgAt<string>(3), Success = true, Revision = "2" };
        });
        rollout.ObserveAsync(default!, default!, default!, default).ReturnsForAnyArgs(
            ci => healthy || ci.ArgAt<string>(2) == "1" ? HealthObservation.Healthy() : HealthObservation.Failed("crashed"));
        rollout.RestoreAsync(default!, default!, default).ReturnsForAnyArgs("1");
        ((IScheduledJobTarget)target).DeployScheduledJobAsync(default!, default).ReturnsForAnyArgs(ci =>
        {
            var request = ci.Arg<ScheduledJobRequest>();
            request.Manifest.Resources[request.Job].IsDeployable.ShouldBeTrue();
            calls.Add($"schedule {request.Job} {request.Schedule}");
            return deploys ? JobRunResult.Succeeded(null) : JobRunResult.Failed("denied");
        });
        return (target, calls);
    }

    private static async Task<RolloutResult> RollOutAsync(IDeploymentTarget target)
    {
        var (manifest, plan) = Load();
        using var dir = new TempDir();
        return await new RolloutEngine().RunAsync(new RolloutRequest
        {
            Target = target, Rollout = (IRolloutTarget)target, Manifest = manifest, Config = new EnvironmentConfig(),
            EnvironmentName = "prod", OutputDirectory = dir.Path, StateDirectory = dir.Path, Jobs = plan,
            Options = new RolloutOptions
            {
                HealthTimeout = TimeSpan.FromSeconds(5), PollInterval = TimeSpan.FromMilliseconds(1), ProbeTimeout = TimeSpan.FromSeconds(2),
                RequiredSuccesses = 1, RollbackTimeout = TimeSpan.FromSeconds(10)
            }
        }, Ct);
    }

    [Fact]
    public async Task ARollout_DeploysItLast()
    {
        var (target, calls) = Target();

        (await RollOutAsync(target)).Outcome.ShouldBe(RolloutOutcome.Succeeded);

        calls.Count.ShouldBe(3);
        calls[^1].ShouldBe("schedule cleanup 0 3 * * *");
    }

    [Fact]
    public async Task AFailedRollout_LeavesTheScheduledJobAlone()
    {
        var (target, calls) = Target(healthy: false);

        (await RollOutAsync(target)).Outcome.ShouldBe(RolloutOutcome.RolledBack);

        calls.ShouldNotContain(c => c.StartsWith("schedule"));
    }

    [Fact]
    public async Task AJobThatCantBeDeployed_FailsTheRollout()
    {
        var result = await RollOutAsync(Target(deploys: false).Target);

        result.Outcome.ShouldBe(RolloutOutcome.RolledBack);
        result.Reason!.ShouldContain("cleanup: scheduled job not deployed: denied");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APlainApply_DeploysItLast_UnlessAServiceFailed(bool healthy)
    {
        var (manifest, plan) = Load();
        var (target, calls) = Target(healthy);

        var results = await JobRunner.ApplyAsync(target, manifest, new EnvironmentConfig(), "out", plan, ct: Ct);

        calls.ShouldBe(healthy ? ["apply all", "schedule cleanup 0 3 * * *"] : ["apply all"]);
        results.Select(r => r.ServiceName).ShouldBe(healthy ? ["api", "cleanup"] : ["api"]);
    }

    [Fact]
    public void ATargetThatCantScheduleJobs_IsRefused_EvenWhenItRunsRunOnceOnes()
    {
        var (manifest, plan) = Load();
        var target = Substitute.For<IDeploymentTarget, IJobTarget>();
        target.DisplayName.Returns("Nomad");

        var audit = ManifestAudit.CheckJobs(ManifestAudit.Run(manifest), plan, target);

        audit.Blocks(strict: false).ShouldBeTrue();
        audit.Diagnostics.ShouldContain(d => d.Resource == "cleanup" && d.Message.Contains("Nomad can't run scheduled jobs"));
    }
}
