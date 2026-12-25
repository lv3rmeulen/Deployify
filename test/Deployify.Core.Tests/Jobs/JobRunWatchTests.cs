using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Jobs;

public sealed class JobRunWatchTests
{
    private readonly List<string> _progress = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private JobRunWatch Watch(int lostAfter = 1) => new(new JobRunRequest
    {
        Manifest = new AspireManifest(), Config = new EnvironmentConfig(), OutputDirectory = "", Job = "migrate",
        Timeout = TimeSpan.FromMinutes(5), OnProgress = _progress.Add
    }, lostAfter);

    private static Task<string?> Fails() => throw new InvalidOperationException("throttled");
    private static Task<string?> Says(string? status) => Task.FromResult(status);

    [Fact]
    public async Task ALookThatFails_IsNotALostRun_AndIsReportedOncePerOutage()
    {
        var watch = Watch();

        (await watch.LookAsync(Fails, Ct)).ShouldBeNull();
        (await watch.LookAsync(Fails, Ct)).ShouldBeNull();
        watch.Lost.ShouldBeFalse();
        (await watch.LookAsync(() => Says("running"), Ct)).ShouldBe("running");
        await watch.LookAsync(Fails, Ct);

        _progress.ShouldBe([
            "could not read the run's state, trying again: throttled",
            "could not read the run's state, trying again: throttled"
        ]);
    }

    [Fact]
    public async Task ARequestThatTimesOut_IsAFailedLook_ButCancellingEndsTheWait()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var watch = Watch();

        (await watch.LookAsync<string>(() => throw new TaskCanceledException("timed out"), cancel.Token)).ShouldBeNull();

        await cancel.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() =>
            watch.LookAsync<string>(() => throw new OperationCanceledException(cancel.Token), cancel.Token));
    }

    [Fact]
    public async Task ARun_IsLostOnlyAfterEnoughLooksInARowDontFindIt()
    {
        var watch = Watch(lostAfter: 2);

        await watch.LookAsync(() => Says(null), Ct);
        watch.Lost.ShouldBeFalse();
        await watch.LookAsync(() => Says("running"), Ct);
        await watch.LookAsync(() => Says(null), Ct);
        watch.Lost.ShouldBeFalse();
        await watch.LookAsync(() => Says(null), Ct);
        watch.Lost.ShouldBeTrue();
        (await watch.GiveUpAsync("gone", "still running", () => throw new InvalidOperationException("no such run"))).ShouldBe("gone");
    }

    [Fact]
    public async Task GivingUp_SaysWhatIsKnown_AndWhetherTheRunWasStopped()
    {
        var watch = Watch(lostAfter: 2);

        await watch.LookAsync(() => Says("running"), Ct);
        (await watch.GiveUpAsync("gone", "still running", () => Task.CompletedTask))
            .ShouldBe("still running after 5 min; it was stopped");

        await watch.LookAsync(Fails, Ct);
        (await watch.GiveUpAsync("gone", "still running", () => throw new InvalidOperationException("denied")))
            .ShouldBe("the run's state could not be read when its 5 min were up, so how it ended is unknown (throttled); " +
                      "it could not be stopped and may still run (denied)");
    }
}
