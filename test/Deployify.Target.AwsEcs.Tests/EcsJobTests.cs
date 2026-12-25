using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>Run-once jobs as standalone ECS tasks.</summary>
public sealed class EcsJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string TaskArn = "arn:aws:ecs:us-east-1:1:task/test-cluster/0123456789abcdef";

    private static EcsDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake, JobPollDelay = (_, _) => Task.CompletedTask };

    private static JobRunRequest Request(string output)
    {
        var config = EcsFixtures.EcsConfigWithSubnets();
        config.ServiceOverrides["worker"] = new ServiceOverride { RunOnce = true };
        var manifest = EcsFixtures.SimpleManifest().WithInferredReferences().WithJobs(config).ForJob("worker");
        return new JobRunRequest { Manifest = manifest, Config = config, OutputDirectory = output, Job = "worker" };
    }

    private static FakeProcessRunner Aws(string stoppedTask)
        => new FakeProcessRunner()
            .When(["describe-services"], new ProcessResult(0, """{"services":[],"failures":[{"reason":"MISSING"}]}""", ""))
            .When(["register-task-definition"], new ProcessResult(0, """{"taskDefinition":{"taskDefinitionArn":"arn:aws:ecs:us-east-1:1:task-definition/worker:3"}}""", ""))
            .When(["run-task"], new ProcessResult(0, $$"""{"tasks":[{"taskArn":"{{TaskArn}}"}],"failures":[]}""", ""))
            .When(["describe-tasks"], new ProcessResult(0, stoppedTask, ""))
            .When(["get-log-events"], new ProcessResult(0, """{"events":[{"timestamp":1,"message":"applying 42"},{"timestamp":2,"message":"error: boom"}]}""", ""));

    [Fact]
    public async Task AJob_RunsAsAStandaloneTask_OnTheServicesNetwork()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Aws("""{"tasks":[{"lastStatus":"STOPPED","containers":[{"name":"worker","exitCode":0}]}]}""");

        var result = await Target(fake).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        result.RunId.ShouldBe("0123456789abcdef");
        var run = fake.Single("run-task").Args.ToList();
        run[run.IndexOf("--task-definition") + 1].ShouldBe("arn:aws:ecs:us-east-1:1:task-definition/worker:3");
        run[run.IndexOf("--network-configuration") + 1].ShouldContain("subnet-abc123");
        run[run.IndexOf("--started-by") + 1].ShouldBe("deployify-job/worker");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("create-service") || c.Args.Contains("update-service"));
    }

    [Fact]
    public async Task AFailedTask_ReportsItsExitCode_AndItsLastLogLines()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Aws("""{"tasks":[{"lastStatus":"STOPPED","stoppedReason":"Essential container in task exited","containers":[{"name":"worker","exitCode":1}]}]}""");

        var result = await Target(fake).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe("exited with code 1 (Essential container in task exited)");
        result.Logs.ShouldBe("applying 42\nerror: boom");
        fake.Single("get-log-events").Args.ShouldContain("worker/worker/0123456789abcdef");
    }

    [Theory]
    [InlineData("""{"tasks":[{"lastStatus":"RUNNING","containers":[{"name":"worker"}]}]}""", false, null)]
    [InlineData("""{"tasks":[{"lastStatus":"STOPPED","containers":[{"name":"daprd","exitCode":0},{"name":"worker","exitCode":2}]}]}""", true, 2)]
    [InlineData("""{"tasks":[{"lastStatus":"STOPPED","stoppedReason":"CannotPullContainerError","containers":[{"name":"worker"}]}]}""", true, null)]
    public void TaskStatus_ReadsTheJobContainersExit(string json, bool stopped, int? exitCode)
    {
        var status = EcsTaskStatus.Parse(json, "worker")!;

        status.Stopped.ShouldBe(stopped);
        status.ExitCode.ShouldBe(exitCode);
    }

    [Fact]
    public async Task ARunningTask_IsStillWaitedFor_WhenAwsFailsOrDoesntListItYet()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var looks = 0;
        var fake = Aws("").When(s => s.Args.Contains("describe-tasks"), _ => ++looks switch
        {
            1 => new ProcessResult(0, """{"tasks":[],"failures":[{"reason":"MISSING"}]}""", ""), // ECS is eventually consistent
            2 => new ProcessResult(254, "", "An error occurred (ThrottlingException): Rate exceeded"),
            _ => new ProcessResult(0, """{"tasks":[{"lastStatus":"STOPPED","containers":[{"name":"worker","exitCode":0}]}]}""", "")
        });

        var result = await Target(fake).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        looks.ShouldBe(3);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("stop-task"));
    }

    [Theory]
    [InlineData(0, "still running after 0 min; it was stopped")]
    [InlineData(254, "still running after 0 min; it could not be stopped and may still run (ecs stop-task failed: AccessDenied)")]
    public async Task ATaskThatRunsTooLong_SaysWhetherItWasStopped(int stopExit, string expected)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Aws("""{"tasks":[{"lastStatus":"RUNNING","containers":[{"name":"worker"}]}]}""")
            .When(["stop-task"], new ProcessResult(stopExit, "", stopExit == 0 ? "" : "AccessDenied"));
        var request = Request(dir);

        var result = await Target(fake).RunJobAsync(new JobRunRequest
        {
            Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir, Job = request.Job, Timeout = TimeSpan.Zero
        }, Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe(expected);
    }
}
