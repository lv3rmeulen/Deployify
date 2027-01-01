using System;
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
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>Run-once jobs as Container Apps jobs.</summary>
public sealed class AcaJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobRunRequest Request(string output)
    {
        var config = AcaFixtures.AcaConfig();
        config.ServiceOverrides["worker"] = new ServiceOverride { RunOnce = true };
        var manifest = AcaFixtures.SimpleManifest().WithInferredReferences().WithJobs(config).ForJob("worker");
        return new JobRunRequest { Manifest = manifest, Config = config, OutputDirectory = output, Job = "worker", Timeout = TimeSpan.FromMinutes(5) };
    }

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake, JobPollDelay = (_, _) => Task.CompletedTask };

    private static FakeProcessRunner Az(params string[] statuses)
    {
        var n = 0;
        return new FakeProcessRunner()
            .When(["account", "show"], new ProcessResult(0, "00000000-0000-0000-0000-000000000000\n", ""))
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["job", "show"], new ProcessResult(1, "", "ResourceNotFound"))
            .When(["job", "create"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.App/jobs/worker"}""", ""))
            .When(["job", "start"], new ProcessResult(0, """{"name":"worker-abc123"}""", ""))
            .When(s => s.Args.Contains("execution") && s.Args.Contains("show"),
                _ => new ProcessResult(0, "{\"properties\":{\"status\":\"" + statuses[Math.Min(n++, statuses.Length - 1)] + "\"}}", ""));
    }

    [Fact]
    public async Task AJob_IsAManualContainerAppsJob_StartedOnce()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Running", "Succeeded");

        var result = await Target(fake).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        result.RunId.ShouldBe("worker-abc123");
        fake.Single("job", "create").Args.ShouldContain("--yaml");

        var spec = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "jobs", "worker.containerappjob.json"), Ct))!;
        spec["type"]!.GetValue<string>().ShouldBe("Microsoft.App/jobs");
        var configuration = spec["properties"]!["configuration"]!;
        configuration["triggerType"]!.GetValue<string>().ShouldBe("Manual");
        configuration["replicaTimeout"]!.GetValue<int>().ShouldBe(300);
        configuration["replicaRetryLimit"]!.GetValue<int>().ShouldBe(0);
        configuration["ingress"].ShouldBeNull();
        spec["properties"]!["template"]!["containers"]![0]!["name"]!.GetValue<string>().ShouldBe("worker");
    }

    [Fact]
    public async Task AFailedExecution_FailsTheJob()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;

        var result = await Target(Az("Failed")).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldStartWith("execution failed");
    }

    [Fact]
    public async Task ARunningExecution_IsStillWaitedFor_WhenAzureFailsOrDoesntListItYet()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var looks = 0;
        var fake = Az("Succeeded").When(s => s.Args.Contains("execution") && s.Args.Contains("show"), _ => ++looks switch
        {
            1 => new ProcessResult(3, "", "ResourceNotFound"),
            2 => new ProcessResult(1, "", "Connection reset by peer"),
            _ => new ProcessResult(0, """{"properties":{"status":"Succeeded"}}""", "")
        });

        var result = await Target(fake).RunJobAsync(Request(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        looks.ShouldBe(3);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("job") && c.Args.Contains("stop"));
    }

    // ── An app or job of the job's name ─────────────────────────────────────

    private static string Listed(params JsonObject?[] tags)
        => new JsonArray([.. tags.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = "worker", ["id"] = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/worker",
            ["tags"] = t
        })]).ToJsonString();

    private static JsonObject Tags(string? environment)
    {
        var tags = new JsonObject { ["deployify-managed-by"] = "deployify" };
        if (environment is not null)
        {
            tags["deployify-env"] = environment;
        }

        return tags;
    }

    private static JobRunRequest ProdRequest(string dir)
    {
        var request = Request(dir);
        request.Config.Name = "prod";
        return request;
    }

    [Theory]
    [InlineData("prod")]
    [InlineData(null)]
    public async Task ThisEnvironmentsAppOfTheJobsName_IsReplacedByTheJob(string? environment)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded").When(["containerapp", "list"], new ProcessResult(0, Listed(Tags(environment)), ""));

        var result = await Target(fake).RunJobAsync(ProdRequest(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("worker"));
        fake.Calls.ShouldContain(c => c.Args.Contains("job") && c.Args.Contains("create"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherAppOfTheJobsName_IsLeftAlone_AndTheJobFails(bool otherEnvironment)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded").When(["containerapp", "list"],
            new ProcessResult(0, Listed(otherEnvironment ? Tags("staging") : null), ""));

        var result = await Target(fake).RunJobAsync(ProdRequest(dir), Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("a Container App named worker");
        result.Detail!.ShouldContain(otherEnvironment ? "'staging'" : "no deployify-managed-by tag");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("create") || c.Args.Contains("update") || c.Args.Contains("start"));
    }

    [Fact]
    public async Task AJobOfTheSameName_ThatIsntThisEnvironments_IsLeftAlone()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded").When(["job", "show"], new ProcessResult(0, "null", ""));

        var result = await Target(fake).RunJobAsync(ProdRequest(dir), Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("a Container Apps job named worker");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("create") || c.Args.Contains("update") || c.Args.Contains("start"));
    }

    [Fact]
    public async Task ThisEnvironmentsJob_IsUpdated()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded")
            .When(["job", "show"], new ProcessResult(0, Tags("prod").ToJsonString(), ""))
            .When(["job", "update"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.App/jobs/worker"}""", ""));

        var result = await Target(fake).RunJobAsync(ProdRequest(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldContain(c => c.Args.Contains("job") && c.Args.Contains("update"));
    }

    // ── Scheduled jobs ──

    private static ScheduledJobRequest Scheduled(string dir)
    {
        var request = ProdRequest(dir);
        return new ScheduledJobRequest
        {
            Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir, Job = "worker", Schedule = "0 3 * * *",
            Timeout = TimeSpan.FromMinutes(30)
        };
    }

    [Fact]
    public async Task AScheduledJob_GetsItsSchedule_AndIsNotStarted()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded");

        var result = await Target(fake).DeployScheduledJobAsync(Scheduled(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldContain(c => c.Args.Contains("job") && c.Args.Contains("create"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("start"));
        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "jobs", "worker.containerappjob.json"), Ct))!["properties"]!["configuration"]!;
        configuration["triggerType"]!.GetValue<string>().ShouldBe("Schedule");
        configuration["scheduleTriggerConfig"]!["cronExpression"]!.GetValue<string>().ShouldBe("0 3 * * *");
        configuration["manualTriggerConfig"].ShouldBeNull();
        configuration["replicaTimeout"]!.GetValue<int>().ShouldBe(1800);
    }

    [Theory]
    [InlineData("Manual", true)]
    [InlineData("Schedule", false)]
    public async Task AJobStartedAnotherWay_IsMadeAnew(string trigger, bool remade)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az("Succeeded")
            .When(["job", "show"], new ProcessResult(0, Tags("prod").ToJsonString(), ""))
            .When(s => s.Args.Contains("properties.configuration.triggerType"), _ => new ProcessResult(0, trigger + "\n", ""))
            .When(["job", "update"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/rg/providers/Microsoft.App/jobs/worker"}""", ""));

        var result = await Target(fake).DeployScheduledJobAsync(Scheduled(dir), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.Any(c => c.Args.Contains("job") && c.Args.Contains("delete")).ShouldBe(remade);
    }

    [Fact]
    public async Task ThePlaceholderOfAScheduledJob_HardlyEverRuns()
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        await Target(Az("Succeeded")).DeployScheduledJobAsync(Scheduled(dir), Ct);

        var path = await AcaDeploymentTarget.WritePlaceholderSpecAsync(Path.Combine(dir, "jobs", "worker.containerappjob.json"), "worker", job: true, Ct);

        var configuration = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!["properties"]!["configuration"]!;
        configuration["triggerType"]!.GetValue<string>().ShouldBe("Schedule");
        configuration["scheduleTriggerConfig"]!["cronExpression"]!.GetValue<string>().ShouldBe("0 0 1 1 *");
    }

    // ── A run whose time is up ──────────────────────────────────────────────

    /// <summary>Out of time from the first look: no timeout, no grace.</summary>
    private static async Task<(JobRunResult Result, FakeProcessRunner Fake)> RunOutOfTimeAsync(params string[] statuses)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = Az(statuses);
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance)
        {
            Runner = fake, JobPollDelay = (_, _) => Task.CompletedTask, JobDeadlineGrace = TimeSpan.Zero
        };
        var request = Request(dir);
        request = new JobRunRequest
        {
            Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir, Job = "worker", Timeout = TimeSpan.Zero
        };
        return (await target.RunJobAsync(request, Ct), fake);
    }

    private static bool Stopped(FakeProcessRunner fake) => fake.Calls.Any(c => c.Args.Contains("job") && c.Args.Contains("stop"));

    [Fact]
    public async Task OutOfTime_ButEndedSinceTheLastLook_IsReportedAsItEnded_NotStopped()
    {
        var (result, fake) = await RunOutOfTimeAsync("Running", "Succeeded");

        result.Success.ShouldBeTrue(result.Detail);
        Stopped(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task OutOfTime_AndStillRunning_IsStopped()
    {
        var (result, fake) = await RunOutOfTimeAsync("Running", "Running", "Stopped");

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("still running");
        result.Detail!.ShouldContain("it was stopped");
        Stopped(fake).ShouldBeTrue();
    }

    [Fact]
    public async Task OutOfTime_ButEndedBeforeTheStopReachedIt_IsReportedAsItEnded()
    {
        var (result, fake) = await RunOutOfTimeAsync("Running", "Running", "Failed");

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldStartWith("execution failed");
        Stopped(fake).ShouldBeTrue();
    }
}
