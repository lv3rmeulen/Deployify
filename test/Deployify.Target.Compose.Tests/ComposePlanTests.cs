using System.IO;
using System;
using System.Linq;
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

namespace Deployify.Target.Compose.Tests;

/// <summary>Plan and diff share one comparison; these pin how docker compose's answers are reported.</summary>
public sealed class ComposePlanTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };

    /// <summary>docker compose with "api" running and the given dry-run answer.</summary>
    private static FakeProcessRunner Docker(ProcessResult dryRun)
        => new FakeProcessRunner()
            .When(["ps", "-a", "--filter"], new ProcessResult(0, "api\n", ""))
            .When(["ps", "--services"], new ProcessResult(0, "api\n", ""))
            .When(["--dry-run"], dryRun);

    [Fact]
    public async Task NoDryRunSupport_IsUnknown_NotUpdate()
    {
        var fake = Docker(new ProcessResult(1, "", "unknown flag: --dry-run"));

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ToUpdate.ShouldBeEmpty();
        plan.Unknown.ShouldHaveSingleItem().Reason.ShouldContain("dry-run");
    }

    [Theory]
    [InlineData("DRY-RUN MODE -  Container testproject-api-1  Recreate", DiffKind.Changed)]
    [InlineData("DRY-RUN MODE -  Container testproject-api-1  Running", DiffKind.Unchanged)]
    public async Task PlanAndDiff_ReadTheDryRunTheSameWay(string dryRunOutput, DiffKind expected)
    {
        var target = Target(Docker(new ProcessResult(0, dryRunOutput, "")));
        var config = Fixtures.ComposeConfig();

        var diff = await target.DiffAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);
        var plan = await target.PlanAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);

        diff.ShouldHaveSingleItem().Kind.ShouldBe(expected);
        (expected == DiffKind.Changed ? plan.ToUpdate : plan.Unchanged).ShouldBe(["api"]);
    }

    /// <summary>A stopped or crashed service was reported as new (#17): it exists, and apply starts it.</summary>
    [Fact]
    public async Task AStoppedService_IsChanged_NotAdded()
    {
        var fake = Docker(new ProcessResult(0, "DRY-RUN MODE -  Container testproject-api-1  Starting", ""))
            .When(["ps", "--services"], new ProcessResult(0, "", ""));

        var diff = await Target(fake).DiffAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        diff.ShouldHaveSingleItem().Kind.ShouldBe(DiffKind.Changed);
        diff[0].Reason.ShouldBe("not running");
    }

    /// <summary>Only running orphans were reported before (#17).</summary>
    [Fact]
    public async Task AStoppedServiceNoLongerInTheAppHost_IsRemoved()
    {
        var fake = Docker(new ProcessResult(0, "", "")).When(["ps", "-a", "--filter"], new ProcessResult(0, "api\nold\n", ""));

        var diff = await Target(fake).DiffAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        diff.Single(d => d.ServiceName == "old").Kind.ShouldBe(DiffKind.Removed);
    }

    [Fact]
    public async Task RunOnceJobContainers_AreNotServices()
    {
        var fake = Docker(new ProcessResult(0, "", ""));

        await Target(fake).DiffAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        fake.Single("ps", "-a", "--filter").Args.ShouldContain("label=com.docker.compose.oneoff=False");
    }

    /// <summary>Any failed dry run was reported as "needs Compose 2.18+" (#17).</summary>
    [Fact]
    public async Task AFailedDryRun_ShowsComposesOwnError()
    {
        var fake = Docker(new ProcessResult(1, "", "pull access denied for registry.example.com/api"));

        var diff = await Target(fake).DiffAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        diff.ShouldHaveSingleItem().Reason.ShouldBe("docker compose up --dry-run failed: pull access denied for registry.example.com/api");
    }

    [Fact]
    public async Task DryRun_UsesTheSameProfilesAsApply()
    {
        var fake = Docker(new ProcessResult(0, "", ""));

        await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(profiles: true), _dir.Path, Ct);

        fake.Single("--dry-run").Args.ShouldContain("--profile");
        fake.Single("--dry-run").Args.ShouldContain("prod");
    }

    [Fact]
    public async Task NoComposeCli_IsUnknown_NotAFirstDeploy()
    {
        var fake = new FakeProcessRunner { Missing = { "docker", "docker-compose", "podman" } };

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ToCreate.ShouldBeEmpty();
        plan.Unknown.ShouldHaveSingleItem().Reason.ShouldBe("neither 'docker compose' nor 'docker-compose' is installed");
    }

    [Fact]
    public async Task UnreachableDocker_IsUnknown_NotAFirstDeploy()
    {
        var fake = new FakeProcessRunner()
            .When(["ps", "--services"], new ProcessResult(1, "", "Cannot connect to the Docker daemon. Is the docker daemon running?"));

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ToCreate.ShouldBeEmpty();
        plan.ToDelete.ShouldBeEmpty();
        plan.Unknown.ShouldHaveSingleItem().Reason.ShouldBe(
            "could not reach Docker: docker compose could not list running services: Cannot connect to the Docker daemon. Is the docker daemon running?");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("--dry-run"));
    }

    [Fact]
    public async Task NothingRunning_IsStillAFirstDeploy()
    {
        var fake = new FakeProcessRunner().When(["ps", "--services"], new ProcessResult(0, "", ""));

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ToCreate.ShouldBe(["api"]);
    }

    /// <summary>
    /// generateMergedFile: false made apply impossible: apply, rollouts and jobs all need the merged file (#16).
    /// It is deprecated and ignored now.
    /// </summary>
    [Fact]
    public async Task GenerateMergedFileFalse_IsIgnored_SoPlanAndApplyWork()
    {
        var fake = Docker(new ProcessResult(0, "", ""));
        var config = Fixtures.ComposeConfig(merged: false);

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);
        var applied = await Target(fake).ApplyAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);

        File.Exists(Path.Combine(_dir.Path, "compose.yml")).ShouldBeTrue();
        plan.Unknown.ShouldBeEmpty();
        applied.ShouldHaveSingleItem().Success.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_ThatCantCheckWhatStarted_SaysSo()
    {
        var config = Fixtures.ComposeConfig();
        await Target(new FakeProcessRunner()).PlanAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "--services"], new ProcessResult(1, "", "Cannot connect to the Docker daemon"));

        var result = (await Target(fake).ApplyAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct)).ShouldHaveSingleItem();

        result.Success.ShouldBeFalse();
        result.Error.ShouldStartWith("docker compose up succeeded, but whether it started couldn't be checked");
    }

    /// <summary>Compose refuses a project name with a space; Deployify now stops before running it (#18).</summary>
    [Fact]
    public async Task ProjectNameWithSpace_IsRefused_BeforeComposeRuns()
    {
        var fake = Docker(new ProcessResult(0, "", ""));

        await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(project: "my shop"), _dir.Path, Ct));

        fake.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheProjectName_IsPassedToCompose()
    {
        var fake = Docker(new ProcessResult(0, "", ""));

        await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(project: "my-shop"), _dir.Path, Ct);

        var ps = fake.Single("ps", "--services");
        ps.FileName.ShouldBe("docker");
        ps.Args.Take(3).ShouldBe(["compose", "-p", "my-shop"]);
    }

    [Fact]
    public void WouldRecreate_MatchesOnlyThisProjectsContainer()
    {
        ComposeDeploymentTarget.WouldRecreate("Container shop-api-1  Recreate", "shop", "api").ShouldBeTrue();
        ComposeDeploymentTarget.WouldRecreate("Container shop-api-worker-1  Recreate", "shop", "api").ShouldBeFalse();
        ComposeDeploymentTarget.WouldRecreate("Container other-api-1  Create", "shop", "api").ShouldBeFalse();
    }
}
