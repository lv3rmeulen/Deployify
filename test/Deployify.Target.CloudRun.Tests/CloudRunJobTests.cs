using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>Run-once jobs as Cloud Run jobs.</summary>
public sealed class CloudRunJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The manifest with a migration project that has no HTTP port, as most don't.</summary>
    private static JobRunRequest Request(string output, EnvironmentConfig config)
    {
        config.ServiceOverrides["migrate"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.Manifest();
        manifest.Resources["migrate"] = new AspireResource
        {
            Type = "project.v0",
            Path = "Migrate/Migrate.csproj",
            Env = new Dictionary<string, string> { ["API_KEY"] = "{api-key.value}", ["API"] = "{api.bindings.http.url}" }
        };
        return new JobRunRequest
        {
            Manifest = manifest.WithInferredReferences().WithJobs(config).ForJob("migrate"),
            Config = config,
            OutputDirectory = output,
            Job = "migrate",
            Timeout = TimeSpan.FromMinutes(5)
        };
    }

    private static FakeProcessRunner Gcloud(string execution)
        => new FakeProcessRunner()
            .When(["secrets", "versions", "access"], new ProcessResult(1, "", "NOT_FOUND"))
            .When(["secrets", "versions", "add"], new ProcessResult(0, "projects/1/secrets/s/versions/4\n", ""))
            .When(["secrets", "create"], new ProcessResult(0, "{}", ""))
            .When(["services", "describe"], new ProcessResult(1, "", "NOT_FOUND"))
            .When(["jobs", "replace"], new ProcessResult(0, "{}", ""))
            .When(["jobs", "execute"], new ProcessResult(0, """{"metadata":{"name":"migrate-x7k2p"}}""", ""))
            .When(["executions", "describe"], new ProcessResult(0, execution, ""))
            .When(["logging", "read"], new ProcessResult(0, """[{"textPayload":"error: boom"},{"textPayload":"applying 42"}]""", ""));

    [Fact]
    public async Task AJob_IsACloudRunJob_ExecutedOnce_WithItsSecretsPinned()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud("""{"status":{"succeededCount":1,"conditions":[{"type":"Completed","status":"True"}]}}""");

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        result.RunId.ShouldBe("migrate-x7k2p");
        fake.Single("jobs", "execute").Args.ShouldContain("--async");

        var spec = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "jobs", "migrate.job.json"), Ct))!;
        spec["kind"]!.GetValue<string>().ShouldBe("Job");
        var task = spec["spec"]!["template"]!["spec"]!["template"]!["spec"]!;
        task["maxRetries"]!.GetValue<int>().ShouldBe(0);
        task["timeoutSeconds"]!.GetValue<long>().ShouldBe(300);
        var container = task["containers"]![0]!;
        container["ports"].ShouldBeNull();
        var env = container["env"]!.AsArray();
        env.Single(e => e!["name"]!.GetValue<string>() == "API_KEY")!["valueFrom"]!["secretKeyRef"]!["key"]!.GetValue<string>().ShouldBe("4");
        env.Single(e => e!["name"]!.GetValue<string>() == "API")!["value"]!.GetValue<string>().ShouldStartWith("https://api-123456.");
    }

    [Fact]
    public async Task AFailedExecution_ReportsCloudRunsMessage_AndTheLogs()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud("""{"status":{"failedCount":1,"conditions":[{"type":"Completed","status":"False","message":"Task migrate-x7k2p-task0 failed with exit code 1"}]}}""");

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe("Task migrate-x7k2p-task0 failed with exit code 1");
        result.Logs.ShouldBe("applying 42\nerror: boom");
    }

    [Theory]
    [InlineData("""{"status":{"runningCount":1}}""", false, false)]
    [InlineData("""{"status":{"succeededCount":1}}""", true, true)]
    [InlineData("""{"status":{"cancelledCount":1,"conditions":[{"type":"Completed","status":"False"}]}}""", true, false)]
    public void ExecutionStatus_IsReadFromCountsAndTheCompletedCondition(string json, bool done, bool succeeded)
    {
        var status = CloudRunExecutionStatus.Parse(json);

        status.Done.ShouldBe(done);
        status.Succeeded.ShouldBe(succeeded);
    }

    [Fact]
    public async Task ARunningExecution_IsStillWaitedFor_WhenGcloudFailsOrDoesntListItYet()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var looks = 0;
        var fake = Gcloud("").When(s => s.Args.Contains("executions") && s.Args.Contains("describe"), _ => ++looks switch
        {
            1 => new ProcessResult(1, "", "NOT_FOUND"),
            2 => new ProcessResult(1, "", "UNAVAILABLE: 503"),
            _ => new ProcessResult(0, """{"status":{"succeededCount":1}}""", "")
        });

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        looks.ShouldBe(3);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("cancel"));
    }

    [Fact]
    public async Task ACanceledRun_CancelsTheExecution_BeforeGivingUp()
    {
        // Ctrl+C while a migration runs: without a cancel it goes on with nobody watching it.
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud("""{"status":{"runningCount":1}}""");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var target = new CloudRunDeploymentTarget(NSubstitute.Substitute.For<IPublisher>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CloudRunDeploymentTarget>.Instance)
        {
            Runner = fake,
            JobPollDelay = (_, token) =>
            {
                cts.Cancel();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        var progress = new List<string>();
        var request = Request(dir, Fixtures.Config());
        request = new JobRunRequest
        {
            Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir, Job = "migrate", Timeout = request.Timeout,
            OnProgress = progress.Add
        };

        await Should.ThrowAsync<OperationCanceledException>(() => target.RunJobAsync(request, cts.Token));

        fake.Calls.Single(c => c.Args.Contains("executions") && c.Args.Contains("cancel")).Args.ShouldContain("migrate-x7k2p");
        progress.ShouldContain(p => p.Contains("canceled execution migrate-x7k2p"));
    }

    // ── A service or job of the job's name ──────────────────────────────────

    private static string Resource(string labels) => "{\"metadata\":{\"name\":\"migrate\",\"labels\":" + labels + "}}";

    private const string Succeeded = """{"status":{"succeededCount":1,"conditions":[{"type":"Completed","status":"True"}]}}""";

    [Theory]
    [InlineData("""{"deployify-managed-by":"deployify","deployify-env":"prod"}""")]
    [InlineData("""{"deployify-managed-by":"deployify"}""")]
    public async Task ThisEnvironmentsServiceOfTheJobsName_IsReplacedByTheJob(string labels)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud(Succeeded).When(["services", "describe"], new ProcessResult(0, Resource(labels), ""));

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldContain(c => c.Args.Contains("services") && c.Args.Contains("delete"));
    }

    [Theory]
    [InlineData("""{"deployify-managed-by":"deployify","deployify-env":"staging"}""", "'staging'")]
    [InlineData("""{"team":"data"}""", "no deployify-managed-by label")]
    public async Task AnotherServiceOfTheJobsName_IsLeftAlone_AndTheJobFails(string labels, string owner)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud(Succeeded).When(["services", "describe"], new ProcessResult(0, Resource(labels), ""));

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("a Cloud Run service named migrate");
        result.Detail!.ShouldContain(owner);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete") || c.Args.Contains("replace") || c.Args.Contains("execute"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("secrets") && c.Args.Contains("add"));
    }

    [Fact]
    public async Task AJobOfTheSameName_ThatIsntThisEnvironments_IsLeftAlone()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud(Succeeded).When(["jobs", "describe"], new ProcessResult(0, Resource("""{"team":"data"}"""), ""));

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("a Cloud Run job named migrate");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("replace") || c.Args.Contains("execute"));
    }

    [Fact]
    public async Task ThisEnvironmentsJob_IsReplaced()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Gcloud(Succeeded).When(["jobs", "describe"],
            new ProcessResult(0, Resource("""{"deployify-managed-by":"deployify","deployify-env":"prod"}"""), ""));

        var result = await Fixtures.Target(fake).RunJobAsync(Request(dir, Fixtures.Config()), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldContain(c => c.Args.Contains("jobs") && c.Args.Contains("replace"));
    }

    // ── A run whose time is up ──────────────────────────────────────────────

    private const string StillRunning = """{"status":{"runningCount":1}}""";

    private const string Cancelled = """{"status":{"cancelledCount":1,"conditions":[{"type":"Completed","status":"False","message":"cancelled"}]}}""";

    /// <summary>Out of time from the first look (no timeout, no grace), the execution's looks being <paramref name="looks"/> in turn.</summary>
    private static async Task<(JobRunResult Result, FakeProcessRunner Fake)> RunOutOfTimeAsync(params string[] looks)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var n = 0;
        var fake = Gcloud(StillRunning).When(s => s.Args.Contains("executions") && s.Args.Contains("describe"),
            _ => new ProcessResult(0, looks[Math.Min(n++, looks.Length - 1)], ""));
        var request = Request(dir, Fixtures.Config());
        request = new JobRunRequest { Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir, Job = "migrate", Timeout = TimeSpan.Zero };
        var target = new CloudRunDeploymentTarget(NSubstitute.Substitute.For<IPublisher>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<CloudRunDeploymentTarget>.Instance)
        {
            Runner = fake, JobPollDelay = (_, _) => Task.CompletedTask, JobDeadlineGrace = TimeSpan.Zero
        };
        return (await target.RunJobAsync(request, Ct), fake);
    }

    private static bool CancelCalled(FakeProcessRunner fake) => fake.Calls.Any(c => c.Args.Contains("executions") && c.Args.Contains("cancel"));

    [Fact]
    public async Task OutOfTime_ButEndedSinceTheLastLook_IsReportedAsItEnded_NotCancelled()
    {
        var (result, fake) = await RunOutOfTimeAsync(StillRunning, Succeeded);

        result.Success.ShouldBeTrue(result.Detail);
        CancelCalled(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task OutOfTime_AndStillRunning_IsCancelled()
    {
        var (result, fake) = await RunOutOfTimeAsync(StillRunning, StillRunning, Cancelled);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("it was stopped");
        CancelCalled(fake).ShouldBeTrue();
    }

    [Fact]
    public async Task OutOfTime_ButEndedBeforeTheCancelReachedIt_IsReportedAsItEnded()
    {
        var (result, fake) = await RunOutOfTimeAsync(StillRunning, StillRunning, Succeeded);

        result.Success.ShouldBeTrue(result.Detail);
        CancelCalled(fake).ShouldBeTrue();
    }
}
