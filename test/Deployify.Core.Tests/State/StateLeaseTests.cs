using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.State;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.State;

public sealed class StateLeaseTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Key = "deployify/prod/lock.json";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(3);

    private readonly TempDir _dir = new();
    private readonly LocalStateBackend _backend;
    private readonly ManualTime _time = ManualTime.At2026();

    public StateLeaseTests() => _backend = LocalStateBackend.ForStateDirectory(_dir.Path);

    private Task<StateLease> AcquireAsync(string operation = "apply", TimeSpan? wait = null, Action<string>? warn = null)
        => StateLease.AcquireAsync(_backend, Key, "prod", operation, Ttl, wait ?? TimeSpan.Zero,
            autoRenew: false, time: _time, onWarning: warn, ct: Ct);

    [Fact]
    public async Task TheLock_RecordsWhoHoldsIt_AndUntilWhen()
    {
        await using var lease = await AcquireAsync();

        var holder = await StateLease.PeekAsync(_backend, Key, _time, Ct);
        holder.ShouldNotBeNull();
        holder.Id.ShouldBe(lease.Info.Id);
        holder.Operation.ShouldBe("apply");
        holder.Who.ShouldBe($"{Environment.UserName}@{Environment.MachineName}");
        holder.ExpiresAt.ShouldBe(_time.Now + Ttl);
    }

    [Fact]
    public async Task AnExpiredLock_IsTakenOver_AndReportedAsThePreviousHolder()
    {
        var crashed = await AcquireAsync("apply");
        _time.Now += Ttl + TimeSpan.FromSeconds(1);

        await using var next = await AcquireAsync("destroy");

        next.Previous.ShouldNotBeNull();
        next.Previous.Id.ShouldBe(crashed.Info.Id);
        (await StateLease.PeekAsync(_backend, Key, _time, Ct))!.Id.ShouldBe(next.Info.Id);
    }

    [Fact]
    public async Task ALiveLock_IsNotTakenOver_EvenAMomentBeforeItExpires()
    {
        await using var holder = await AcquireAsync();
        _time.Now += Ttl - TimeSpan.FromSeconds(1);

        await Should.ThrowAsync<StateLockedException>(() => AcquireAsync());
    }

    [Fact]
    public async Task Renew_PushesTheExpiryOut()
    {
        await using var lease = await AcquireAsync();
        _time.Now += TimeSpan.FromMinutes(2);

        (await lease.RenewAsync(Ct)).ShouldBeTrue();

        (await StateLease.PeekAsync(_backend, Key, _time, Ct))!.ExpiresAt.ShouldBe(_time.Now + Ttl);
    }

    [Fact]
    public async Task AHolderWhoseLockWasTakenOver_LosesIt_AndDoesNotDeleteTheNewOne()
    {
        string? warning = null;
        var slow = await AcquireAsync(warn: w => warning = w);
        _time.Now += Ttl + TimeSpan.FromSeconds(1);
        await using var next = await AcquireAsync("destroy");

        (await slow.RenewAsync(Ct)).ShouldBeFalse();
        slow.Lost.ShouldBeTrue();
        warning.ShouldNotBeNull().ShouldContain("taken over");

        await slow.DisposeAsync();
        (await StateLease.PeekAsync(_backend, Key, _time, Ct))!.Id.ShouldBe(next.Info.Id);
    }

    [Fact]
    public async Task ForceUnlock_NeedsTheHoldersId()
    {
        var lease = await AcquireAsync();

        await Should.ThrowAsync<InvalidOperationException>(() => StateLease.ForceUnlockAsync(_backend, Key, "not-it", Ct));
        (await StateLease.ForceUnlockAsync(_backend, Key, lease.Info.Id, Ct)).ShouldBeTrue();
        (await StateLease.ForceUnlockAsync(_backend, Key, lease.Info.Id, Ct)).ShouldBeFalse();

        await using var again = await AcquireAsync();
        await lease.DisposeAsync(); // its lock is gone; releasing must not remove the new one
        (await StateLease.PeekAsync(_backend, Key, _time, Ct))!.Id.ShouldBe(again.Info.Id);
    }

    [Fact]
    public async Task AnUnreadableLock_CountsAsFree()
    {
        await _backend.WriteAsync(Key, Encoding.UTF8.GetBytes("not json"), null, Ct);

        await using var lease = await AcquireAsync();

        lease.Previous.ShouldBeNull();
    }

    [Fact]
    public async Task Waiting_GetsTheLock_OnceTheHolderReleasesIt()
    {
        var holder = await StateLease.AcquireAsync(_backend, Key, "prod", "apply", Ttl, TimeSpan.Zero, autoRenew: false, ct: Ct);

        var waiting = StateLease.AcquireAsync(_backend, Key, "prod", "destroy", Ttl, TimeSpan.FromSeconds(30), autoRenew: false, ct: Ct);
        await Task.Delay(200, Ct);
        waiting.IsCompleted.ShouldBeFalse();
        await holder.DisposeAsync();

        await using var got = await waiting.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        got.Info.Operation.ShouldBe("destroy");
    }

    [Fact]
    public async Task AutoRenew_KeepsALongRunningLockAlive()
    {
        await using var lease = await StateLease.AcquireAsync(_backend, Key, "prod", "apply",
            TimeSpan.FromSeconds(3), TimeSpan.Zero, autoRenew: true, ct: Ct);
        var first = lease.Info.ExpiresAt;

        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);

        (await StateLease.PeekAsync(_backend, Key, ct: Ct))!.ExpiresAt.ShouldBeGreaterThan(first);
    }

    [Fact]
    public async Task ALeaseThatRunsOutUnrenewed_IsLost_BeforeItExpires()
    {
        string? warning = null;
        await using var lease = await AcquireAsync(warn: w => warning = w);
        _time.Now += Ttl - StateLease.SafetyMargin(Ttl) - TimeSpan.FromSeconds(1);
        lease.Lost.ShouldBeFalse();

        _time.Now += TimeSpan.FromSeconds(1);

        lease.Lost.ShouldBeTrue();
        warning.ShouldNotBeNull().ShouldContain("could not be renewed");
        await WaitForCancellationAsync(lease.LostToken);
        Should.Throw<StateLockLostException>(lease.ThrowIfLost);
    }

    [Fact]
    public async Task ALostLease_StaysLost_EvenIfARenewalWouldSucceed()
    {
        await using var lease = await AcquireAsync();
        _time.Now += Ttl - TimeSpan.FromSeconds(10);
        lease.Lost.ShouldBeTrue();

        (await lease.RenewAsync(Ct)).ShouldBeFalse();

        lease.Lost.ShouldBeTrue();
    }

    [Fact]
    public async Task ATakenOverLease_CancelsItsToken()
    {
        var slow = await AcquireAsync();
        _time.Now += Ttl + TimeSpan.FromSeconds(1);
        await using var next = await AcquireAsync("destroy");

        (await slow.RenewAsync(Ct)).ShouldBeFalse();

        await WaitForCancellationAsync(slow.LostToken);
        await slow.DisposeAsync();
        (await StateLease.PeekAsync(_backend, Key, _time, Ct))!.Id.ShouldBe(next.Info.Id);
    }

    [Fact]
    public async Task ARenewal_MovesTheDeadlineOut()
    {
        await using var lease = await AcquireAsync();
        _time.Now += TimeSpan.FromMinutes(2);
        (await lease.RenewAsync(Ct)).ShouldBeTrue();

        _time.Now += TimeSpan.FromMinutes(2);

        lease.Lost.ShouldBeFalse();
        lease.LostToken.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task AFailedRenewal_DoesNotMoveTheDeadline()
    {
        var failing = new FailingWrites(_backend);
        await using var lease = await StateLease.AcquireAsync(failing, Key, "prod", "apply", Ttl, TimeSpan.Zero,
            autoRenew: false, time: _time, ct: Ct);
        var expires = lease.Info.ExpiresAt;
        failing.Fail = true;
        _time.Now += TimeSpan.FromMinutes(2);

        await Should.ThrowAsync<StateBackendException>(() => lease.RenewAsync(Ct));
        _time.Now += TimeSpan.FromSeconds(31);

        lease.Lost.ShouldBeTrue();
        lease.Info.ExpiresAt.ShouldBe(expires);
    }

    [Fact]
    public async Task AnUnrenewedLeaseThatNoOneTookOver_IsStillReleased()
    {
        var lease = await AcquireAsync();
        _time.Now += Ttl;
        lease.Lost.ShouldBeTrue();

        await lease.DisposeAsync();

        (await _backend.ReadAsync(Key, Ct)).ShouldBeNull();
    }

    private static async Task WaitForCancellationAsync(CancellationToken token)
    {
        var cancelled = new TaskCompletionSource();
        await using var _ = token.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    /// <summary>A backend whose writes fail (as an unreachable one would) once <see cref="Fail"/> is set.</summary>
    private sealed class FailingWrites(IStateBackend inner) : IStateBackend
    {
        public bool Fail { get; set; }

        public string Description => inner.Description;

        public Task<StateBlob?> ReadAsync(string key, CancellationToken ct = default) => inner.ReadAsync(key, ct);

        public Task<string> WriteAsync(string key, byte[] data, string? expectedETag, CancellationToken ct = default)
            => Fail ? throw new StateBackendException("unreachable") : inner.WriteAsync(key, data, expectedETag, ct);

        public Task DeleteAsync(string key, string? expectedETag, CancellationToken ct = default) => inner.DeleteAsync(key, expectedETag, ct);

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct = default) => inner.ListAsync(prefix, ct);
    }

    [Fact]
    public void TheRunUrl_ComesFromTheCiEnvironment()
    {
        var saved = Environment.GetEnvironmentVariable("DEPLOYIFY_RUN_URL");
        try
        {
            Environment.SetEnvironmentVariable("DEPLOYIFY_RUN_URL", "https://ci.example/run/7");
            LockInfo.DetectRunUrl().ShouldBe("https://ci.example/run/7");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEPLOYIFY_RUN_URL", saved);
        }
    }

    public void Dispose() => _dir.Dispose();
}
