using System.Linq;
using System.IO;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

public sealed class NomadConsulRolloutTests
{
    private static NomadConsulDeploymentTarget Target()
        => new(Substitute.For<IPublisher>(), NullLogger<NomadConsulDeploymentTarget>.Instance,
            NullLoggerFactory.Instance);

    [Fact]
    public void Target_SupportsHealthGatedRollouts()
        => Target().ShouldBeAssignableTo<IRolloutTarget>();

    [Fact]
    public async Task GeneratedJobs_HaveAutoRevert_ByDefault()
    {
        using var dir = new Fixtures.TempDir();

        var paths = await Target().GenerateAsync(
            Fixtures.SimpleManifest(), Fixtures.EnvConfig(), dir.Path, TestContext.Current.CancellationToken);
        var serviceJobs = 0;
        foreach (var p in paths)
        {
            // The ingress gateway job has no update block; every service job reverts by itself.
            var text = await File.ReadAllTextAsync(p, TestContext.Current.CancellationToken);
            if (text.Contains("\"Update\""))
            {
                text.ShouldContain("\"AutoRevert\": true");
                serviceJobs++;
            }
        }

        serviceJobs.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task UpdateTimings_ComeFromConfig()
    {
        using var dir = new Fixtures.TempDir();
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.Update = new Deployify.Target.Nomad.NomadUpdateSettings { HealthyDeadline = "20m", ProgressDeadline = "1h" };

        var paths = await Target().GenerateAsync(
            Fixtures.SimpleManifest(), Fixtures.EnvConfig(consulCfg: cfg), dir.Path, TestContext.Current.CancellationToken);

        var job = await Deployify.Tests.Shared.NomadJobJson.ReadAsync(paths.First(p => p.EndsWith("api.nomad.json")));
        ((long?)job.Group["Update"]!["MinHealthyTime"]).ShouldBe(Deployify.Tests.Shared.NomadJobJson.Seconds(30));
        ((long?)job.Group["Update"]!["HealthyDeadline"]).ShouldBe(Deployify.Tests.Shared.NomadJobJson.Seconds(1200));
        ((long?)job.Group["Update"]!["ProgressDeadline"]).ShouldBe(Deployify.Tests.Shared.NomadJobJson.Seconds(3600));
    }

    [Fact]
    public async Task AutoRevert_CanBeTurnedOff()
    {
        using var dir = new Fixtures.TempDir();
        var cfg = Fixtures.DefaultConsulCfg();
        cfg.AutoRevert = false;
        var env = Fixtures.EnvConfig(consulCfg: cfg);

        var paths = await Target().GenerateAsync(
            Fixtures.SingleService("api"), env, dir.Path, TestContext.Current.CancellationToken);

        paths.ShouldNotBeEmpty();
        foreach (var p in paths)
        {
            (await File.ReadAllTextAsync(p, TestContext.Current.CancellationToken)).ShouldContain("\"AutoRevert\": false");
        }

        (await Target().HasNativeRollbackAsync(env, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }
}
