using System;
using System.Collections.Generic;
using System.IO;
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

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>Run-once jobs as Kubernetes Jobs.</summary>
public sealed class KubernetesJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset At = new(2026, 12, 12, 15, 4, 5, TimeSpan.Zero);

    private static (EnvironmentConfig Config, AspireManifest Manifest) Setup()
    {
        var config = Fixtures.KubernetesConfig();
        config.ServiceOverrides["migrations"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["migrations"] = new AspireResource
        {
            Type = "project.v0",
            Path = "Migrations/Migrations.csproj",
            Env = new Dictionary<string, string> { ["REDIS"] = "{redis.bindings.tcp.host}" },
            Bindings = new Dictionary<string, AspireBinding> { ["http"] = new() { ContainerPort = 8080, Protocol = "http" } }
        };
        return (config, manifest.WithInferredReferences().WithJobs(config).ForJob("migrations"));
    }

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
        {
            Processes = fake,
            JobPollDelay = (_, _) => Task.CompletedTask,
            Clock = () => At
        };

    private static JobRunRequest Request(EnvironmentConfig config, AspireManifest manifest, string output) => new()
    {
        Manifest = manifest,
        Config = config,
        OutputDirectory = output,
        Job = "migrations",
        Timeout = TimeSpan.FromMinutes(5)
    };

    [Fact]
    public async Task AJob_IsAppliedAsABatchJob_InItsOwnNamespace_AndWatchedUntilItSucceeds()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var looks = 0;
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0,
                ++looks < 2 ? """{"status":{"active":1}}""" : """{"status":{"succeeded":1,"conditions":[{"type":"Complete","status":"True"}]}}""", ""));

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        result.RunId.ShouldBe("test-migrations/migrations-20261212-150405");
        looks.ShouldBe(2);

        var jobDir = Path.Combine(dir.Path, "migrations");
        File.Exists(Path.Combine(jobDir, "deployment.yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(jobDir, "service.yaml")).ShouldBeFalse();
        var yaml = (await File.ReadAllTextAsync(Path.Combine(jobDir, "job.yaml"), Ct)).ReplaceLineEndings("\n");
        yaml.ShouldContain("apiVersion: batch/v1");
        yaml.ShouldContain("kind: Job");
        yaml.ShouldContain("name: migrations-20261212-150405");
        yaml.ShouldContain("backoffLimit: 0");
        yaml.ShouldContain("activeDeadlineSeconds: 300");
        yaml.ShouldContain("ttlSecondsAfterFinished: 86400");
        yaml.ShouldContain("restartPolicy: Never");
        yaml.ShouldContain("deployify/job: migrations");
        yaml.ShouldNotContain("Probe");
        // Its configuration comes from the ConfigMap a service of that name would get.
        File.Exists(Path.Combine(jobDir, "configmap.yaml")).ShouldBeTrue();
        fake.Calls.ShouldContain(c => c.Args.Contains("apply") && c.Args.Any(a => a.EndsWith("job.yaml", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFailedJob_ReportsWhy_WithTheEndOfItsOutput()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0,
                """{"status":{"failed":1,"conditions":[{"type":"Failed","status":"True","reason":"BackoffLimitExceeded","message":"Job has reached the specified backoff limit"}]}}""", ""))
            .When(["logs"], new ProcessResult(0, "Applying migration 42\nerror: column exists\n", ""));

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe("BackoffLimitExceeded: Job has reached the specified backoff limit");
        result.Logs!.ShouldContain("error: column exists");
        fake.Single("logs").Sensitive.ShouldBeTrue();
    }

    [Fact]
    public async Task AJobThatRunsTooLong_IsDeleted()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0, """{"status":{"active":1}}""", ""));

        var result = await Target(fake).RunJobAsync(new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = dir.Path, Job = "migrations", Timeout = TimeSpan.Zero
        }, Ct);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldStartWith("still running after");
        fake.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("job") && c.Args.Contains("migrations-20261212-150405"));
    }

    [Fact]
    public async Task Plan_DoesntListAJobsNamespaceAsRemoved()
    {
        // The job's namespace carries a service namespace's labels, but the job is wanted: not a service that left.
        var config = Fixtures.KubernetesConfig();
        config.ServiceOverrides["migrations"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["migrations"] = new AspireResource { Type = "project.v0", Path = "Migrations/Migrations.csproj" };
        manifest = manifest.WithInferredReferences().WithJobs(config);
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0,
                KubernetesNamespaceList.Of("test", "test-api", "test-migrations", "test-old"), ""))
            .When(["diff"], new ProcessResult(0, "", ""));

        var plan = await Target(fake).PlanAsync(manifest, config, dir.Path, Ct);

        plan.ToDelete.ShouldBe(["old"]);
    }

    [Fact]
    public async Task TheDeploymentFromWhenItRanAsAService_IsRemoved()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var progress = new List<string>();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, """{"kind":"Deployment"}""", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0, """{"status":{"succeeded":1}}""", ""));

        await Target(fake).RunJobAsync(new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = dir.Path, Job = "migrations", OnProgress = progress.Add
        }, Ct);

        fake.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("deployment") && c.Args.Contains("migrations"));
        progress.ShouldContain(p => p.Contains("from when it ran as a service"));
    }

    [Theory]
    [InlineData("""{"status":{}}""", false, false, null)]
    [InlineData("""{"status":{"succeeded":1}}""", true, false, null)]
    [InlineData("""{"status":{"conditions":[{"type":"SuccessCriteriaMet","status":"True"}]}}""", true, false, null)]
    [InlineData("""{"status":{"conditions":[{"type":"Failed","status":"True","reason":"DeadlineExceeded"}]}}""", false, true, "DeadlineExceeded")]
    [InlineData("""{"status":{"conditions":[{"type":"Failed","status":"False"}]}}""", false, false, null)]
    public void JobStatus_IsReadFromTheCountsAndConditions(string json, bool succeeded, bool failed, string? reason)
    {
        var status = KubernetesJobStatus.Parse(json);

        status.Succeeded.ShouldBe(succeeded);
        status.Failed.ShouldBe(failed);
        status.Reason.ShouldBe(reason);
    }

    [Fact]
    public void RunNames_FitInALabel()
        => KubernetesDeploymentTarget.RunName(new string('m', 70), At).Length.ShouldBeLessThanOrEqualTo(63);

    /// <summary>The run's pod with the job's container ended and a sidecar (daprd) still running.</summary>
    private static string PodWithSidecar(int exitCode, string reason = "Completed")
        => """{"kind":"List","items":[{"status":{"phase":"Running","containerStatuses":[""" +
           """{"name":"daprd","state":{"running":{"startedAt":"2026-12-12T15:04:10Z"}}},""" +
           "{\"name\":\"migrations\",\"state\":{\"terminated\":{\"exitCode\":" + exitCode + ",\"reason\":\"" + reason + "\"}}}]}}]}";

    [Fact]
    public async Task AJobWhoseSidecarKeepsRunning_SucceedsWhenItsOwnContainerDoes_AndTheJobIsStopped()
    {
        // Dapr's sidecar (or a mesh proxy) keeps the pod, and so the Job, running after the job is done.
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0, """{"status":{"active":1}}""", ""))
            .When(s => s.Args.Contains("pods") && s.Args.Contains("job-name=migrations-20261212-150405"),
                _ => new ProcessResult(0, PodWithSidecar(0), ""));

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Single("delete", "job", "migrations-20261212-150405");
    }

    [Fact]
    public async Task AJobWhoseOwnContainerFails_FailsWithItsExitCode_WithoutWaitingForTheSidecar()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(0, """{"status":{"active":1}}""", ""))
            .When(s => s.Args.Contains("pods"), _ => new ProcessResult(0, PodWithSidecar(3, "OOMKilled"), ""))
            .When(s => s.Args.Contains("logs"), _ => new ProcessResult(0, "migration 0042 failed", ""));

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe("exited with code 3 (OOMKilled)");
        result.Logs.ShouldBe("migration 0042 failed");
        fake.Single("delete", "job", "migrations-20261212-150405");
    }

    [Fact]
    public async Task AJobsPod_NamesItsContainerAsTheDefault_SoLogsReadItNextToASidecar()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"),
                _ => new ProcessResult(0, """{"status":{"succeeded":1,"conditions":[{"type":"Complete","status":"True"}]}}""", ""));

        await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        var yaml = await File.ReadAllTextAsync(Path.Combine(dir.Path, "migrations", "job.yaml"), Ct);
        yaml.ShouldContain("kubectl.kubernetes.io/default-container: \"migrations\"");
    }

    [Fact]
    public async Task OnVault_AJobsSecretsAreRenderedOnce_ByAnInitContainer()
    {
        // A sidecar agent would keep the pod running after the job ends.
        var config = SecretManifests.Config(Core.SecretBackends.SecretBackendType.Vault);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");
        svc.UsesVaultAgent.ShouldBeTrue();

        var job = Manifests.KubernetesManifestBuilder.BuildJob(svc, "api-run", TimeSpan.FromMinutes(5))
            .Single(f => f.FileName == Manifests.KubernetesManifestBuilder.JobFileName);
        var deployment = Manifests.KubernetesManifestBuilder.Build(svc).Single(f => f.FileName == "deployment.yaml");

        Manifests.KubernetesManifestBuilder.ToText(job.Model).ShouldContain("vault.hashicorp.com/agent-pre-populate-only: \"true\"");
        Manifests.KubernetesManifestBuilder.ToText(deployment.Model).ShouldNotContain("agent-pre-populate-only");
    }

    [Fact]
    public async Task AJobsPods_CarryDeployifysLabel()
    {
        var config = SecretManifests.Config(Core.SecretBackends.SecretBackendType.Inline);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");

        var job = Manifests.KubernetesManifestBuilder.BuildJob(svc, "api-run", TimeSpan.FromMinutes(5))
            .Single(f => f.FileName == Manifests.KubernetesManifestBuilder.JobFileName);
        var yaml = Manifests.KubernetesManifestBuilder.ToText(job.Model).ReplaceLineEndings("\n");

        var template = yaml[yaml.IndexOf("  template:", StringComparison.Ordinal)..];
        template.ShouldContain("app.kubernetes.io/managed-by: deployify");
    }

    [Theory]
    [InlineData("job")]
    [InlineData("pods")]
    public async Task ARunningJob_IsStillWaitedFor_WhenKubectlFails(string failing)
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var failed = false;
        var looks = 0;
        ProcessResult Answer(string kind, string json)
        {
            if (kind == failing && !failed)
            {
                failed = true;
                return new ProcessResult(1, "", "Unable to connect to the server: net/http: TLS handshake timeout");
            }

            return new ProcessResult(0, json, "");
        }

        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"),
                _ => Answer("job", ++looks < 3 ? """{"status":{"active":1}}""" : """{"status":{"succeeded":1}}"""))
            .When(s => s.Args.Contains("pods"), _ => Answer("pods", """{"items":[]}"""));

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        failed.ShouldBeTrue();
        result.Success.ShouldBeTrue(result.Detail);
        looks.ShouldBe(3);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete") && c.Args.Contains("job"));
    }

    [Fact]
    public async Task AJobWhoseStateStaysUnknown_FailsAtItsTimeout_AndIsDeleted()
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"), _ => new ProcessResult(1, "", "connection refused"));

        var result = await Target(fake).RunJobAsync(new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = dir.Path, Job = "migrations", Timeout = TimeSpan.Zero
        }, Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldNotBeNull().ShouldContain("how it ended is unknown");
        result.Detail.ShouldEndWith("; it was stopped");
        fake.Single("delete", "job", "migrations-20261212-150405");
    }

    // ── A run whose time is up ──────────────────────────────────────────────

    private const string Active = """{"status":{"active":1}}""";

    private const string Complete = """{"status":{"succeeded":1,"conditions":[{"type":"Complete","status":"True"}]}}""";

    /// <summary>Out of time from the first look (no timeout), the Job's looks being <paramref name="looks"/> in turn.</summary>
    private static async Task<(JobRunResult Result, FakeProcessRunner Fake)> RunOutOfTimeAsync(params string[] looks)
    {
        var (config, manifest) = Setup();
        using var dir = new TempDir();
        var n = 0;
        var fake = new FakeProcessRunner()
            .When(s => s.Args.Contains("get") && s.Args.Contains("deployment"), _ => new ProcessResult(0, "", ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("job"),
                _ => new ProcessResult(0, looks[Math.Min(n++, looks.Length - 1)], ""));
        var request = Request(config, manifest, dir.Path);
        request = new JobRunRequest { Manifest = request.Manifest, Config = request.Config, OutputDirectory = dir.Path, Job = "migrations", Timeout = TimeSpan.Zero };
        return (await Target(fake).RunJobAsync(request, Ct), fake);
    }

    private static bool Deleted(FakeProcessRunner fake) => fake.Calls.Any(c => c.Args.Contains("delete") && c.Args.Contains("job"));

    [Fact]
    public async Task OutOfTime_ButEndedSinceTheLastLook_IsReportedAsItEnded_NotDeleted()
    {
        var (result, fake) = await RunOutOfTimeAsync(Active, Complete);

        result.Success.ShouldBeTrue(result.Detail);
        Deleted(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task OutOfTime_AndStillRunning_IsDeleted()
    {
        var (result, fake) = await RunOutOfTimeAsync(Active, Active);

        result.Success.ShouldBeFalse();
        result.Detail!.ShouldContain("still running");
        Deleted(fake).ShouldBeTrue();
    }
}
