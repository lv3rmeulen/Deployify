using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Host.Tests;

/// <summary>Run-once jobs on plain hosts.</summary>
public sealed class HostJobTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobRunRequest Request(string output, List<string>? progress = null)
    {
        var config = Fixtures.Config(h => h.Hosts = ["web01", "web02"]);
        config.ServiceOverrides["worker"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.Manifest().WithInferredReferences().WithJobs(config).ForJob("worker");
        return new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = output, Job = "worker", OnProgress = progress is null ? null : progress.Add
        };
    }

    [Fact]
    public async Task AJob_RunsOnTheFirstHostOnly_WithoutInstallingAService()
    {
        var output = Fixtures.TempDir();
        Fixtures.FakePackage(output, "worker");
        var hosts = new Dictionary<string, FakeHost>();

        var result = await Fixtures.Target(hosts).RunJobAsync(Request(output), Ct);

        result.Success.ShouldBeTrue(result.Detail);
        hosts["web01"].Log.ShouldHaveSingleItem().ShouldStartWith("run ");
        hosts["web01"].Applied.ShouldBeEmpty();
        hosts.TryGetValue("web02", out var second).ShouldBeTrue();
        second!.Log.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedOrStoppedRun_IsReportedWithItsOutput()
    {
        var output = Fixtures.TempDir();
        Fixtures.FakePackage(output, "worker");
        var hosts = new Dictionary<string, FakeHost> { ["web01"] = new("web01") { RunResult = new(3, false, "error: boom") } };

        var failed = await Fixtures.Target(hosts).RunJobAsync(Request(output), Ct);
        hosts["web01"].RunResult = new(null, true, "still going");
        var stopped = await Fixtures.Target(hosts).RunJobAsync(Request(output), Ct);

        failed.Success.ShouldBeFalse();
        failed.Detail.ShouldBe("exited with code 3");
        failed.Logs.ShouldBe("error: boom");
        stopped.Detail!.ShouldStartWith("still running after");
    }

    [Fact]
    public async Task TheServiceFromWhenItRanAsOne_IsRemovedFromEveryHost()
    {
        var output = Fixtures.TempDir();
        Fixtures.FakePackage(output, "worker");
        var hosts = new Dictionary<string, FakeHost> { ["web01"] = new("web01"), ["web02"] = new("web02") };
        var progress = new List<string>();
        var request = Request(output, progress);
        foreach (var host in hosts.Values)
        {
            host.Runs("worker", "prod-worker", "v1-old", "fp-old");
        }

        await Fixtures.Target(hosts).RunJobAsync(request, Ct);

        hosts.Values.ShouldAllBe(h => h.Log.Any(l => l.StartsWith("delete prod-worker", StringComparison.Ordinal)));
        progress.ShouldContain(p => p.Contains("from when it ran as a service"));
    }
}
