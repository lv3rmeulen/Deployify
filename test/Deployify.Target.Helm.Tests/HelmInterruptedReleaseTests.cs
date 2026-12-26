using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// A killed helm leaves its release pending-install, pending-upgrade or pending-rollback, and Helm
/// then refuses every upgrade until the operation is ended. A deploy ends it: at once when this
/// process killed that helm itself, otherwise once it has been pending longer than helm can run.
/// </summary>
public sealed class HelmInterruptedReleaseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake) { Clock = () => Now };

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static string Deployment(long generation)
        => "{\"metadata\":{\"name\":\"api\",\"generation\":" + generation + "},\"spec\":{\"replicas\":1},\"status\":{}}";

    /// <summary>
    /// The release api in test-api, with its history, oldest first. helm rollback, uninstall and
    /// upgrade change it as Helm would; an upgrade can be made to be killed part-way.
    /// </summary>
    private sealed class Release
    {
        public List<(int Revision, string Status, DateTimeOffset Updated)> History { get; } = [];

        public bool KillNextUpgrade { get; set; }

        public FakeProcessRunner Fake { get; }

        public Release(params (int Revision, string Status, TimeSpan Ago)[] history)
        {
            foreach (var (revision, status, ago) in history)
            {
                History.Add((revision, status, Now - ago));
            }

            Fake = new FakeProcessRunner()
                .When(["get", "deployment", "api"], Ok(Deployment(7)))
                .When(c => c.FileName == "helm" && c.Args.Contains("status"), _ => Status())
                .When(c => c.FileName == "helm" && c.Args.Contains("history"), _ => Ok(HistoryJson()))
                .When(c => c.FileName == "helm" && c.Args.Contains("rollback"), c =>
                {
                    Supersede();
                    History.Add((Next, "deployed", Now));
                    return Ok();
                })
                .When(c => c.FileName == "helm" && c.Args.Contains("uninstall"), _ =>
                {
                    History.Clear();
                    return Ok();
                })
                .When(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("--install"), _ =>
                {
                    if (History.Count > 0 && History[^1].Status.StartsWith("pending-", StringComparison.Ordinal))
                    {
                        return new ProcessResult(1, "", "Error: UPGRADE FAILED: another operation (install/upgrade/rollback) is in progress");
                    }

                    var status = History.Count == 0 ? "pending-install" : "pending-upgrade";
                    History.Add((Next, status, Now));
                    if (KillNextUpgrade)
                    {
                        // ProcessRunner kills helm and throws; the revision stays pending.
                        KillNextUpgrade = false;
                        throw new OperationCanceledException();
                    }

                    Supersede();
                    History[^1] = (History[^1].Revision, "deployed", Now);
                    return Ok();
                });
        }

        private int Next => History.Count == 0 ? 1 : History[^1].Revision + 1;

        private void Supersede()
        {
            for (var i = 0; i < History.Count; i++)
            {
                if (History[i].Status == "deployed")
                {
                    History[i] = (History[i].Revision, "superseded", History[i].Updated);
                }
            }
        }

        private ProcessResult Status()
            => History.Count == 0
                ? new ProcessResult(1, "", "Error: release: not found")
                : Ok("{\"name\":\"api\",\"namespace\":\"test-api\",\"version\":" + History[^1].Revision +
                     ",\"info\":{\"status\":\"" + History[^1].Status + "\"}}");

        private string HistoryJson()
            => "[" + string.Join(",", History.Select(h =>
                $$"""{"revision":{{h.Revision}},"updated":"{{h.Updated.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}}00Z","status":"{{h.Status}}","chart":"api-0.1.0"}""")) + "]";

        /// <summary>The helm calls, as their words before the first flag: "rollback api 3", "status api", "upgrade".</summary>
        public List<string> HelmCommands
            => [.. Fake.Calls.Where(c => c.FileName == "helm")
                .Select(c => c.Args[0] == "upgrade" ? "upgrade" : string.Join(" ", c.Args.TakeWhile(a => !a.StartsWith('-'))))];
    }

    private static async Task<AppliedRevision> ApplyAsync(HelmDeploymentTarget target, EnvironmentConfig? config = null)
    {
        using var dir = new TempDir();
        config ??= Fixtures.Config();
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        return await target.ApplyServiceAsync(Fixtures.Manifest(), config, dir.Path, "api", Ct);
    }

    [Fact]
    public async Task AnUpgradeLeftPending_ByAnEarlierRun_IsRolledBack_ThenUpgraded()
    {
        var release = new Release((3, "deployed", TimeSpan.FromHours(2)), (4, "pending-upgrade", TimeSpan.FromMinutes(20)));

        var applied = await ApplyAsync(Target(release.Fake));

        applied.Success.ShouldBeTrue(applied.Error);
        release.Fake.Single("rollback", "api", "3");
        release.HelmCommands.Where(c => c is "rollback api 3" or "upgrade").ToList().ShouldBe(["rollback api 3", "upgrade"]);
        release.History[^1].Status.ShouldBe("deployed");
    }

    [Fact]
    public async Task ARecentPendingRelease_IsLeftAlone_AndTheErrorSaysHowToEndIt()
    {
        // A helm that a killed CI job left running, or one started by hand, may still be at work.
        var release = new Release((3, "deployed", TimeSpan.FromHours(2)), (4, "pending-upgrade", TimeSpan.FromMinutes(1)));

        var applied = await ApplyAsync(Target(release.Fake));

        applied.Success.ShouldBeFalse();
        applied.Error.ShouldNotBeNull();
        applied.Error.ShouldContain("pending-upgrade");
        applied.Error.ShouldContain("started 1 min ago");
        applied.Error.ShouldContain("helm rollback api 3 --namespace test-api");
        release.HelmCommands.ShouldNotContain("upgrade");
        release.HelmCommands.ShouldNotContain(c => c.StartsWith("rollback", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithWait_APendingReleaseIsGivenHelmTimeout_BeforeItIsEnded()
    {
        var release = new Release((3, "deployed", TimeSpan.FromHours(2)), (4, "pending-upgrade", TimeSpan.FromMinutes(10)));

        var applied = await ApplyAsync(Target(release.Fake), Fixtures.Config(helm: new { wait = true, timeout = "15m" }));

        applied.Success.ShouldBeFalse();
        applied.Error!.ShouldContain("pending for 15 min");
    }

    [Fact]
    public async Task AFirstInstallLeftPending_IsUninstalled_ThenInstalledAgain()
    {
        var release = new Release((1, "pending-install", TimeSpan.FromMinutes(30)));

        var applied = await ApplyAsync(Target(release.Fake));

        applied.Success.ShouldBeTrue(applied.Error);
        release.HelmCommands.Where(c => c is "uninstall api" or "upgrade").ToList().ShouldBe(["uninstall api", "upgrade"]);
        release.History.Single().ShouldBe((1, "deployed", Now));
    }

    [Fact]
    public async Task WithNoFinishedRevisionLeft_TheReleaseIsLeftForAPerson()
    {
        // helm.historyMax dropped every revision but the pending one.
        var release = new Release((9, "pending-upgrade", TimeSpan.FromMinutes(30)));

        var applied = await ApplyAsync(Target(release.Fake));

        applied.Success.ShouldBeFalse();
        applied.Error!.ShouldContain("no finished revision to go back to");
        release.HelmCommands.ShouldNotContain("upgrade");
        release.HelmCommands.ShouldNotContain("uninstall api");
    }

    [Fact]
    public async Task TheSnapshot_IsARevisionThatFinished_NotThePendingOne()
    {
        var release = new Release((3, "deployed", TimeSpan.FromHours(2)), (4, "pending-rollback", TimeSpan.FromMinutes(20)));

        var snapshot = await Target(release.Fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct);

        release.Fake.Single("rollback", "api", "3");
        snapshot.Revision.ShouldBe("5");
        snapshot.Data["releaseStatus"].ShouldBe("deployed");
    }

    [Fact]
    public async Task AfterACancelledUpgrade_TheRollbackEndsItAtOnce()
    {
        // Cancelling a run kills the upgrade it was in; the rollback comes seconds later, in the same process.
        var release = new Release((3, "deployed", TimeSpan.FromHours(2))) { KillNextUpgrade = true };
        var target = Target(release.Fake);
        var snapshot = await target.CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct);

        await Should.ThrowAsync<OperationCanceledException>(() => ApplyAsync(target));
        release.History[^1].ShouldBe((4, "pending-upgrade", Now));

        var generation = await target.RestoreAsync(Fixtures.Config(), snapshot, Ct);

        generation.ShouldBe("7");
        release.History[^1].Status.ShouldBe("deployed");
        release.HelmCommands.Where(c => c.StartsWith("rollback", StringComparison.Ordinal)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task OnlyThisProcessesOwnKill_SkipsTheWait()
    {
        // A second target (another process) finds the same young pending revision and leaves it alone.
        var release = new Release((3, "deployed", TimeSpan.FromHours(2))) { KillNextUpgrade = true };
        await Should.ThrowAsync<OperationCanceledException>(() => ApplyAsync(Target(release.Fake)));

        var applied = await ApplyAsync(Target(release.Fake));

        applied.Success.ShouldBeFalse();
        applied.Error!.ShouldContain("may still be running");
    }

    [Fact]
    public async Task AFirstInstallCancelled_IsUninstalledByTheRollback()
    {
        var release = new Release { KillNextUpgrade = true };
        var target = Target(release.Fake);
        var snapshot = await target.CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct);
        snapshot.Existed.ShouldBeFalse();
        await Should.ThrowAsync<OperationCanceledException>(() => ApplyAsync(target));

        (await target.RestoreAsync(Fixtures.Config(), snapshot, Ct)).ShouldBeNull();

        release.History.ShouldBeEmpty();
    }

    // ── helm history and durations ───────────────────────────────────────────

    [Fact]
    public void History_IsReadWithHelmsNanosecondTimes_OldestFirst()
    {
        var history = HelmRunner.ParseHistory("""
            [{"revision":2,"updated":"2026-12-26T13:02:11.123456789+01:00","status":"pending-upgrade"},
             {"revision":1,"updated":"2026-12-26T12:00:00Z","status":"deployed"}]
            """);

        history.Select(h => h.Revision).ShouldBe([1, 2]);
        history[1].IsPending.ShouldBeTrue();
        history[0].IsPending.ShouldBeFalse();
        history[1].Updated.ShouldBe(new DateTimeOffset(2026, 12, 26, 12, 2, 11, TimeSpan.Zero).AddTicks(1234567));
    }

    [Theory]
    [InlineData("5m", 300)]
    [InlineData("90s", 90)]
    [InlineData("1h30m", 5400)]
    [InlineData("1.5m", 90)]
    [InlineData("10m0s", 600)]
    [InlineData("0", 0)]
    public void HelmDurations_AreRead(string text, int seconds)
    {
        HelmTargetConfig.TryParseDuration(text, out var duration).ShouldBeTrue();
        duration.ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    [Theory]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("five minutes")]
    [InlineData("5m!")]
    public void NotADuration_IsRefused(string text)
        => HelmTargetConfig.TryParseDuration(text, out _).ShouldBeFalse();

    [Fact]
    public void WithoutWait_HelmsOwnFiveMinutesApply()
    {
        new HelmTargetConfig { Timeout = "20m" }.OperationTimeout.ShouldBe(TimeSpan.FromMinutes(5));
        new HelmTargetConfig { Wait = true, Timeout = "20m" }.OperationTimeout.ShouldBe(TimeSpan.FromMinutes(20));
        new HelmTargetConfig { Wait = true, Timeout = "soon" }.OperationTimeout.ShouldBe(TimeSpan.FromMinutes(5));
    }
}
