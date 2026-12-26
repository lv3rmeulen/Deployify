using System;
using System.Collections.Generic;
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

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// Run-once jobs on Helm run as the Kubernetes target's Jobs. A job that used to run as a service first
/// has that service's release uninstalled: Helm relabels what it installs, so the Kubernetes job run's
/// cleanup can't find its Service or Ingress, and the release record would stay.
/// </summary>
public sealed class HelmJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static (EnvironmentConfig Config, AspireManifest Manifest) Setup()
    {
        var config = Fixtures.Config();
        config.ServiceOverrides["migrations"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.Manifest();
        manifest.Resources["migrations"] = new AspireResource { Type = "project.v0", Path = "Migrations/Migrations.csproj" };
        return (config, manifest.WithInferredReferences().WithJobs(config));
    }

    /// <summary>A cluster where the run succeeds at once, and the release migrations exists when <paramref name="released"/>.</summary>
    private static FakeProcessRunner Cluster(bool released)
        => new FakeProcessRunner()
            .When(c => c.FileName == "helm" && c.Args.Contains("status"), _ => released
                ? Ok("{\"name\":\"migrations\",\"namespace\":\"test-migrations\",\"version\":2,\"info\":{\"status\":\"deployed\"}}")
                : new ProcessResult(1, "", "Error: release: not found"))
            .When(c => c.FileName == "kubectl" && c.Args.Contains("get") && c.Args.Contains("job"),
                _ => Ok("""{"status":{"succeeded":1,"conditions":[{"type":"Complete","status":"True"}]}}"""));

    private static JobRunRequest Request(EnvironmentConfig config, AspireManifest manifest, string output) => new()
    {
        Manifest = manifest.ForJob("migrations"),
        Config = config,
        OutputDirectory = output,
        Job = "migrations",
        Timeout = TimeSpan.FromMinutes(5)
    };

    [Fact]
    public async Task AJobThatRanAsAService_HasThatRelease_Uninstalled_BeforeItRuns()
    {
        var (config, manifest) = Setup();
        var fake = Cluster(released: true);
        var progress = new List<string>();
        using var dir = new TempDir();
        var request = Request(config, manifest, dir.Path);
        request = new JobRunRequest
        {
            Manifest = request.Manifest, Config = request.Config, OutputDirectory = request.OutputDirectory,
            Job = request.Job, Timeout = request.Timeout, OnProgress = progress.Add
        };

        var result = await Target(fake).RunJobAsync(request, Ct);

        result.Success.ShouldBeTrue(result.Detail);
        var uninstall = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("uninstall"));
        var apply = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Args.Contains("apply"));
        uninstall.ShouldBeGreaterThanOrEqualTo(0);
        fake.Calls[uninstall].Args.ShouldContain("test-migrations");
        apply.ShouldBeGreaterThan(uninstall);
        progress.ShouldContain("uninstalled release test-migrations/migrations from when it ran as a service");
    }

    [Fact]
    public async Task AJobThatNeverRanAsAService_UninstallsNothing()
    {
        var (config, manifest) = Setup();
        var fake = Cluster(released: false);
        using var dir = new TempDir();

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("uninstall"));
    }

    [Fact]
    public async Task WithoutHelm_TheJobDoesntRun()
    {
        var (config, manifest) = Setup();
        var fake = Cluster(released: true);
        fake.Missing.Add("helm");
        using var dir = new TempDir();

        var result = await Target(fake).RunJobAsync(Request(config, manifest, dir.Path), Ct);

        result.Success.ShouldBeFalse();
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && c.Args.Contains("apply"));
    }

    [Fact]
    public async Task Plan_DoesntListAJobsNamespaceAsRemoved()
    {
        // The job's namespace carries a service namespace's labels, but the job is wanted: not a service that left.
        var (config, manifest) = Setup();
        var fake = new FakeProcessRunner()
            .When(c => c.FileName == "helm" && c.Args.Contains("list"), _ => Ok("[]"))
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                Ok(KubernetesNamespaceList.Of("test", "test-migrations", "test-old")));
        using var dir = new TempDir();

        var plan = await Target(fake).PlanAsync(manifest, config, dir.Path, Ct);

        plan.ToDelete.ShouldBe(["old"]);
    }
}
