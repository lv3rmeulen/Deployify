using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.ResourceSources;

/// <summary>
/// An <see cref="IResourceSource"/> that asks its platform for every resource at a fixed
/// interval. Derived classes only write <see cref="GetResourcesAsync"/>; a failed poll is logged
/// and skipped, so an unreachable platform never empties the dashboard.
/// </summary>
public abstract class PollingResourceSource(ResourceSourceOptions options, ILogger logger) : IResourceSource
{
    private readonly SemaphoreSlim _refresh = new(0, 1);

    protected ResourceSourceOptions Options { get; } = options;

    protected ILogger Logger { get; } = logger;

    public abstract string DisplayName { get; }

    /// <summary>Everything that exists right now. Throws when the platform can't be asked.</summary>
    protected abstract Task<IReadOnlyList<ResourceSnapshot>> GetResourcesAsync(CancellationToken ct);

    public abstract IAsyncEnumerable<ResourceLogLine> WatchLogsAsync(string resourceName, bool follow, CancellationToken ct);

    public abstract Task<ResourceCommandResult> ExecuteCommandAsync(string resourceName, string commandName, CancellationToken ct);

    public async IAsyncEnumerable<IReadOnlyList<ResourceSnapshot>> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var failing = false;
        while (!ct.IsCancellationRequested)
        {
            IReadOnlyList<ResourceSnapshot>? resources = null;
            try
            {
                resources = await GetResourcesAsync(ct);
                if (failing)
                {
                    Logger.LogInformation("{Source}: reachable again.", DisplayName);
                    failing = false;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                yield break;
            }
            catch (Exception ex)
            {
                // Logged once per outage, not on every poll.
                if (!failing)
                {
                    Logger.LogWarning("{Source}: could not read resources ({Error}); showing the last known state.",
                        DisplayName, ex.Message);
                    failing = true;
                }
            }

            if (resources is not null)
            {
                yield return resources;
            }

            try
            {
                await _refresh.WaitAsync(Options.PollInterval, ct);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    /// <summary>
    /// One log of everything a resource runs in, now and later: follows each of <paramref name="instances"/>,
    /// asks again every poll interval, and follows the ones that came along since (after a deploy or a restart).
    /// Ends when the resource is gone (null) and its instances' logs have ended. The first log to fail stops
    /// the others, and its exception is thrown.
    /// </summary>
    /// <param name="instances">What can be followed right now, by a key that no later instance has.</param>
    protected async IAsyncEnumerable<ResourceLogLine> FollowInstancesAsync(
        Func<IReadOnlyDictionary<string, Func<CancellationToken, IAsyncEnumerable<ResourceLogLine>>>?> instances,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var merged = Channel.CreateBounded<ResourceLogLine>(new BoundedChannelOptions(1000) { SingleReader = true });
        var following = FollowAsync();
        try
        {
            await foreach (var line in merged.Reader.ReadAllAsync(ct))
            {
                yield return line;
            }
        }
        finally
        {
            await stop.CancelAsync();
            await following;
        }

        async Task FollowAsync()
        {
            var followed = new Dictionary<string, Task>(StringComparer.Ordinal);
            Exception? failure = null;
            try
            {
                while (true)
                {
                    var current = instances();
                    foreach (var (key, open) in current ?? new Dictionary<string, Func<CancellationToken, IAsyncEnumerable<ResourceLogLine>>>())
                    {
                        if (!followed.ContainsKey(key))
                        {
                            followed[key] = PumpAsync(open);
                        }
                    }

                    if (current is null && followed.Values.All(t => t.IsCompleted))
                    {
                        break;
                    }

                    await Task.Delay(Options.PollInterval, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The reader went away, or a log failed.
            }
            catch (Exception ex)
            {
                failure = ex;
                await stop.CancelAsync();
            }

            try
            {
                await Task.WhenAll(followed.Values);
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }

            merged.Writer.TryComplete(failure);
        }

        async Task PumpAsync(Func<CancellationToken, IAsyncEnumerable<ResourceLogLine>> open)
        {
            try
            {
                await foreach (var line in open(stop.Token))
                {
                    await merged.Writer.WriteAsync(line, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Stopped.
            }
            catch
            {
                await stop.CancelAsync();
                throw;
            }
        }
    }

    public void RequestRefresh()
    {
        try
        {
            _refresh.Release();
        }
        catch (SemaphoreFullException)
        {
            // A refresh is already pending.
        }
    }

    public virtual ValueTask DisposeAsync()
    {
        _refresh.Dispose();
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
