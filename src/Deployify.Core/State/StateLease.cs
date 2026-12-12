using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Core.State;

/// <summary>Who holds an environment's lock, as stored in the lock key.</summary>
public sealed class LockInfo
{
    public string Id { get; set; } = string.Empty;

    /// <summary>What the holder is doing: apply, destroy, rollback, …</summary>
    public string Operation { get; set; } = string.Empty;

    /// <summary><c>user@host</c>.</summary>
    public string Who { get; set; } = string.Empty;

    /// <summary>The CI run that holds it, when known.</summary>
    public string? RunUrl { get; set; }

    public DateTimeOffset AcquiredAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>A lock for this process, with the CI run URL taken from the environment when there is one.</summary>
    public static LockInfo ForThisProcess(string operation, DateTimeOffset now, TimeSpan ttl) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12],
        Operation = operation,
        Who = $"{Environment.UserName}@{Environment.MachineName}",
        RunUrl = DetectRunUrl(),
        AcquiredAt = now,
        ExpiresAt = now + ttl
    };

    /// <summary>One line for messages: <c>ci@runner-7, apply, since 14:02 (run: …)</c>.</summary>
    public string Describe(DateTimeOffset now)
    {
        var age = now - AcquiredAt;
        var since = age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : $"{AcquiredAt.ToLocalTime():g}";
        return $"{Who}, {Operation}, started {since} (lock id {Id})" + (RunUrl is null ? "" : $", run: {RunUrl}");
    }

    internal static string? DetectRunUrl() => Services.ReleaseContext.DetectRunUrl();
}

/// <summary>Another run holds the lock.</summary>
public sealed class StateLockedException(string environment, LockInfo holder, DateTimeOffset now)
    : Exception($"Environment '{environment}' is locked by {holder.Describe(now)}. " +
                $"If that run is no longer going, wait for the lock to expire ({holder.ExpiresAt.ToLocalTime():T}) " +
                $"or run 'deployify state unlock {holder.Id}'.")
{
    public LockInfo Holder { get; } = holder;
}

/// <summary>This run no longer holds the environment's lock, so it stopped instead of deploying alongside another run.</summary>
public sealed class StateLockLostException(string message) : Exception(message);

/// <summary>
/// An environment lock built on <see cref="IStateBackend"/> compare-and-swap, so every backend
/// gets the same semantics: the lock is a key holding a <see cref="LockInfo"/> with an expiry;
/// taking it is "create if absent" (or "replace if expired"); the holder renews it in the
/// background, and a run that crashes frees it once it expires.
/// </summary>
/// <remarks>
/// The lease counts as lost once someone else's write replaces it, or once it comes within
/// <see cref="SafetyMargin"/> of its expiry without having been renewed (the backend was
/// unreachable, say): from then on another run may take it. A lost lease cancels
/// <see cref="LostToken"/>, which the run's work is linked to, so the run stops rather than
/// deploying alongside the new holder; it never becomes the holder again.
/// </remarks>
public sealed class StateLease : IAsyncDisposable
{
    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IStateBackend _backend;
    private readonly TimeProvider _time;
    private readonly TimeSpan _ttl;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Action<string>? _onWarning;
    private readonly CancellationTokenSource _lost = new();
    private readonly ITimer _deadlineTimer;
    private readonly string _environment;
    private string _etag;
    private Task? _renewal;
    private bool _released;
    private DateTimeOffset _deadline;
    private volatile string? _lostReason;
    private volatile bool _takenOver;

    private StateLease(IStateBackend backend, string key, string environment, LockInfo info, string etag, TimeSpan ttl,
        TimeProvider time, LockInfo? previous, Action<string>? onWarning)
    {
        _backend = backend;
        Key = key;
        _environment = environment;
        Info = info;
        _etag = etag;
        _ttl = ttl;
        _time = time;
        Previous = previous;
        _onWarning = onWarning;
        _deadline = info.ExpiresAt - SafetyMargin(ttl);
        _deadlineTimer = time.CreateTimer(_ => CheckDeadline(), null, Until(_deadline), Timeout.InfiniteTimeSpan);
    }

    public string Key { get; }
    public LockInfo Info { get; }

    /// <summary>An expired lock this one replaced: a run that ended without releasing it.</summary>
    public LockInfo? Previous { get; }

    /// <summary>
    /// True once this holder can no longer count on the lock: someone else took it over, or it
    /// came close to expiring without being renewed. A lost lease stays lost.
    /// </summary>
    public bool Lost
    {
        get
        {
            CheckDeadline();
            return _lostReason is not null;
        }
    }

    /// <summary>Cancelled when the lease is lost. Link the run's work to it so it stops.</summary>
    public CancellationToken LostToken => _lost.Token;

    /// <summary>
    /// How long before its expiry an unrenewed lease counts as lost: a sixth of the TTL (30
    /// seconds of the default 180), for clock differences between machines and for the run to stop.
    /// </summary>
    public static TimeSpan SafetyMargin(TimeSpan ttl) => ttl / 6;

    /// <summary>Throws <see cref="StateLockLostException"/> when the lease is lost.</summary>
    public void ThrowIfLost()
    {
        if (Lost)
        {
            throw new StateLockLostException(_lostReason!);
        }
    }

    /// <summary>
    /// Takes the lock at <paramref name="key"/>, waiting up to <paramref name="wait"/> while
    /// another live holder has it. Throws <see cref="StateLockedException"/> when it stays taken.
    /// </summary>
    public static async Task<StateLease> AcquireAsync(
        IStateBackend backend, string key, string environment, string operation, TimeSpan ttl, TimeSpan wait,
        bool autoRenew = true, TimeProvider? time = null, Action<string>? onWarning = null, CancellationToken ct = default)
    {
        time ??= TimeProvider.System;
        var deadline = time.GetUtcNow() + wait;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            var info = LockInfo.ForThisProcess(operation, now, ttl);
            var data = JsonSerializer.SerializeToUtf8Bytes(info, s_json);

            var current = await backend.ReadAsync(key, ct);
            LockInfo? holder = null;
            try
            {
                if (current is null)
                {
                    var etag = await backend.WriteAsync(key, data, null, ct);
                    return Start(new StateLease(backend, key, environment, info, etag, ttl, time, null, onWarning), autoRenew);
                }

                holder = Parse(current.Data);
                if (holder is null || holder.ExpiresAt <= now)
                {
                    var etag = await backend.WriteAsync(key, data, current.ETag, ct);
                    return Start(new StateLease(backend, key, environment, info, etag, ttl, time, holder, onWarning), autoRenew);
                }
            }
            catch (StateConflictException)
            {
                // Someone else got there first; look again.
                continue;
            }

            if (now >= deadline)
            {
                throw new StateLockedException(environment, holder!, now);
            }

            var pause = TimeSpan.FromSeconds(Math.Min(5, (deadline - now).TotalSeconds));
            await Task.Delay(pause, time, ct);
        }
    }

    /// <summary>The current holder, or null when the lock is free (an expired holder counts as free).</summary>
    public static async Task<LockInfo?> PeekAsync(IStateBackend backend, string key, TimeProvider? time = null, CancellationToken ct = default)
    {
        var current = await backend.ReadAsync(key, ct);
        var holder = current is null ? null : Parse(current.Data);
        return holder is not null && holder.ExpiresAt > (time ?? TimeProvider.System).GetUtcNow() ? holder : null;
    }

    /// <summary>
    /// Removes the lock if <paramref name="lockId"/> still holds it. Returns false when the lock
    /// is already free; throws when someone else holds it now, so a stale id can't free a live lock.
    /// </summary>
    public static async Task<bool> ForceUnlockAsync(IStateBackend backend, string key, string lockId, CancellationToken ct = default)
    {
        var current = await backend.ReadAsync(key, ct);
        if (current is null)
        {
            return false;
        }

        var holder = Parse(current.Data);
        if (holder is not null && holder.Id != lockId)
        {
            throw new InvalidOperationException(
                $"The lock is held by {holder.Describe(DateTimeOffset.UtcNow)}, not by lock id {lockId}.");
        }

        await backend.DeleteAsync(key, current.ETag, ct);
        return true;
    }

    /// <summary>Pushes the expiry out by one TTL. Returns false, and marks the lease lost, when someone else has taken it.</summary>
    public async Task<bool> RenewAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_released || Lost)
            {
                return false;
            }

            var previous = Info.ExpiresAt;
            var expires = _time.GetUtcNow() + _ttl;
            Info.ExpiresAt = expires;
            try
            {
                _etag = await _backend.WriteAsync(Key, JsonSerializer.SerializeToUtf8Bytes(Info, s_json), _etag, ct);
            }
            catch (StateConflictException)
            {
                Info.ExpiresAt = previous;
                MarkLost($"The state lock of '{_environment}' was taken over by another run after it expired, so this run " +
                         "stopped instead of deploying alongside it. Check what that run did, then run this one again.",
                    takenOver: true);
                return false;
            }
            catch
            {
                // Not renewed: the deadline stays where the last renewal put it.
                Info.ExpiresAt = previous;
                throw;
            }

            if (Lost)
            {
                // The deadline passed while the write was under way; the run has already been told to stop.
                return false;
            }

            _deadline = expires - SafetyMargin(_ttl);
            _deadlineTimer.Change(Until(_deadline), Timeout.InfiniteTimeSpan);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops renewing and deletes the lock. Never throws: an unreleased lock simply expires.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_released)
        {
            return;
        }

        await _stop.CancelAsync();
        if (_renewal is not null)
        {
            try
            {
                await _renewal;
            }
            catch
            {
                // Renewal errors were already reported.
            }
        }

        await _gate.WaitAsync();
        try
        {
            _released = true;
            await _deadlineTimer.DisposeAsync();

            // Also when the lease ran out unrenewed: the delete is compare-and-swap, so it only
            // removes the lock while no one else has taken it.
            if (!_takenOver)
            {
                await _backend.DeleteAsync(Key, _etag, CancellationToken.None);
            }
        }
        catch (StateConflictException) when (_lostReason is not null)
        {
            // Someone else holds it now; theirs to release.
        }
        catch (Exception ex)
        {
            _onWarning?.Invoke($"Could not release the state lock ({ex.Message}); it expires at {Info.ExpiresAt.ToLocalTime():T}.");
        }
        finally
        {
            _gate.Release();
            _stop.Dispose();
        }
    }

    private TimeSpan Until(DateTimeOffset at)
    {
        var delay = at - _time.GetUtcNow();
        return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
    }

    private void CheckDeadline()
    {
        if (_lostReason is null && !_released && _time.GetUtcNow() >= _deadline)
        {
            MarkLost($"The state lock of '{_environment}' could not be renewed before it ran out (lock id {Info.Id}), " +
                     "so it may be taken over by another run. This run stopped instead of deploying alongside it; " +
                     "check the environment, then run it again.",
                takenOver: false);
        }
    }

    /// <summary>Marks the lease lost once, warns, and cancels <see cref="LostToken"/> off this thread.</summary>
    private void MarkLost(string reason, bool takenOver)
    {
        if (Interlocked.CompareExchange(ref _lostReason, reason, null) is not null)
        {
            return;
        }

        _takenOver = takenOver;
        _onWarning?.Invoke(reason);

        // Cancelling runs the callbacks of everything linked to the token; not under the gate, and not in a getter.
        _ = Task.Run(() =>
        {
            try
            {
                _lost.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        });
    }

    private static StateLease Start(StateLease lease, bool autoRenew)
    {
        if (autoRenew)
        {
            lease._renewal = lease.RenewLoopAsync();
        }

        return lease;
    }

    private async Task RenewLoopAsync()
    {
        var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.FromSeconds(1).Ticks, _ttl.Ticks / 3));
        while (!_stop.IsCancellationRequested && !Lost)
        {
            try
            {
                await Task.Delay(interval, _time, _stop.Token);
                await RenewAsync(_stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                // A blip: try again next time round, while the lock hasn't expired yet.
                _onWarning?.Invoke($"Could not renew the state lock: {ex.Message}");
            }
        }
    }

    internal static LockInfo? Parse(byte[] data)
    {
        try
        {
            return JsonSerializer.Deserialize<LockInfo>(data, s_json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
