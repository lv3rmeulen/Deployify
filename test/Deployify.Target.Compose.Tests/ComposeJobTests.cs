using System;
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

namespace Deployify.Target.Compose.Tests;

/// <summary>Run-once jobs with 'docker compose run'.</summary>
public sealed class ComposeJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance)
        {
            Processes = fake,
            Clock = () => new DateTimeOffset(2026, 12, 12, 15, 4, 5, TimeSpan.Zero)
        };

    private static JobRunRequest Request(string output, TimeSpan? timeout = null)
    {
        var config = Fixtures.ComposeConfig();
        config.ServiceOverrides["worker"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.SimpleManifest().WithInferredReferences().WithJobs(config).ForJob("worker");
        return new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = output, Job = "worker", Timeout = timeout ?? TimeSpan.FromMinutes(5)
        };
    }

    [Fact]
    public async Task AJob_RunsOnceInTheProject_FromAComposeFileOfItsOwn()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner().When(["run"], new ProcessResult(0, "migrated\n", ""));

        var result = await Target(fake).RunJobAsync(Request(dir.Path), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        result.RunId.ShouldBe("testproject-worker-run-20261212150405");
        var run = fake.Single("run");
        run.Args.ShouldContain("--rm");
        run.Args.ShouldContain("--no-deps");
        run.Args[run.Args.ToList().IndexOf("-p") + 1].ShouldBe("testproject");
        run.Args[^1].ShouldBe("worker");
        run.Sensitive.ShouldBeTrue();

        var file = await File.ReadAllTextAsync(Path.Combine(dir.Path, "worker", "compose.yml"), Ct);
        file.ShouldContain("restart: \"no\"");
        file.ShouldNotContain("depends_on");
        file.ShouldNotContain("ports:");
    }

    [Fact]
    public async Task AFailedJob_ReportsItsExitCodeAndOutput()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner().When(["run"], new ProcessResult(3, "step 1\n", "error: boom\n"));

        var result = await Target(fake).RunJobAsync(Request(dir.Path), Ct);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldBe("exited with code 3");
        result.Logs!.ShouldContain("error: boom");
    }
}
