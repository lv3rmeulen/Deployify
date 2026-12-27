using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Deployify.Core.ResourceSources;
using Microsoft.Extensions.Logging;

namespace Deployify.ResourceServer;

/// <summary>
/// Watches the source once, however many dashboards are connected, and fans the changes out.
/// Keeps the current set so a dashboard that connects (or reconnects) gets it straight away.
/// </summary>
internal sealed class ResourceHub : IAsyncDisposable
{
    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_longestRetry = TimeSpan.FromSeconds(30);

    private readonly IResourceSource _source;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly List<Channel<IReadOnlyList<ResourceChange>>> _subscribers = [];
    private readonly TaskCompletionSource _firstSet = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private Dictionary<string, ResourceSnapshot> _current = new(StringComparer.Ordinal);
    private Task? _loop;

    public ResourceHub(IResourceSource source, ILogger logger)
    {
        _source = source;
        _logger = logger;
    }

    /// <summary>How long a new subscriber waits for the source's first set before it gets an empty one.</summary>
    public TimeSpan FirstSetTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public IReadOnlyCollection<ResourceSnapshot> Current
    {
        get
        {
            lock (_gate)
            {
                return [.. _current.Values];
            }
        }
    }

    public void Start() => _loop ??= Task.Run(() => RunAsync(_stop.Token));

    /// <summary>
    /// The current set (parents first) and a stream of the changes after it. Dispose the
    /// subscription to stop receiving.
    /// </summary>
    public async Task<Subscription> SubscribeAsync(CancellationToken ct)
    {
        Start();
        try
        {
            await _firstSet.Task.WaitAsync(FirstSetTimeout, ct);
        }
        catch (TimeoutException)
        {
            // The platform is slow or unreachable: show an empty list now, the resources arrive as changes.
        }

        var channel = Channel.CreateUnbounded<IReadOnlyList<ResourceChange>>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        lock (_gate)
        {
            _subscribers.Add(channel);
            return new Subscription(this, channel, ResourceSetDiff.ParentsFirst(_current.Values));
        }
    }

    /// <summary>
    /// Watches the source until the hub stops. A watch that fails or ends before that is started again, after a
    /// delay that grows while it keeps failing. Until then dashboards stay connected and see the last known state.
    /// </summary>
    private async Task RunAsync(CancellationToken ct)
    {
        var retry = s_firstRetry;
        var failing = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Exception? error = null;
                try
                {
                    await foreach (var set in _source.WatchAsync(ct))
                    {
                        Publish(set);
                        retry = s_firstRetry;
                        if (failing)
                        {
                            _logger.LogInformation("Watching {Source} again.", _source.DisplayName);
                            failing = false;
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    error = ex;
                }

                ct.ThrowIfCancellationRequested();

                // Logged once per outage, not on every try.
                if (!failing)
                {
                    _logger.LogWarning(error, "Watching {Source} stopped; showing the last known state while trying again.",
                        _source.DisplayName);
                    failing = true;
                }

                await Task.Delay(retry, ct);
                retry = retry * 2 < s_longestRetry ? retry * 2 : s_longestRetry;
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The hub is stopping.
        }
        finally
        {
            lock (_gate)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryComplete();
                }
            }
        }
    }

    internal void Publish(IReadOnlyList<ResourceSnapshot> set)
    {
        lock (_gate)
        {
            set = [.. set.Select(WithCreatedAt)];
            var changes = Order(ResourceSetDiff.Compare(_current, set));
            _current = ResourceSetDiff.ToMap(set);
            if (changes.Count > 0)
            {
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryWrite(changes);
                }
            }
        }

        _firstSet.TrySetResult();
    }

    /// <summary>
    /// The dashboard needs a creation time: it stops watching for good at a resource without one. For a source
    /// that doesn't know it, that is when the resource started, or else when it was first seen. It stays the
    /// same from then on, so that a poll that finds nothing new sends nothing.
    /// </summary>
    private ResourceSnapshot WithCreatedAt(ResourceSnapshot resource)
        => resource.CreatedAt is not null
            ? resource
            : resource with
            {
                CreatedAt = _current.GetValueOrDefault(resource.Name)?.CreatedAt ?? resource.StartedAt ?? DateTimeOffset.UtcNow
            };

    /// <summary>Upserts parents before children, then deletions children before parents.</summary>
    private static IReadOnlyList<ResourceChange> Order(IReadOnlyList<ResourceChange> changes)
        =>
        [
            .. changes.Where(c => c.Upsert is not null).OrderBy(c => c.Upsert!.Parent is null ? 0 : 1),
            .. changes.Where(c => c.Deleted is not null).OrderBy(c => c.Deleted!.Parent is null ? 1 : 0)
        ];

    private void Unsubscribe(Channel<IReadOnlyList<ResourceChange>> channel)
    {
        lock (_gate)
        {
            _subscribers.Remove(channel);
        }

        channel.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            await _loop;
        }

        _stop.Dispose();
    }

    internal sealed class Subscription(
        ResourceHub hub, Channel<IReadOnlyList<ResourceChange>> channel, IReadOnlyList<ResourceSnapshot> initial) : IDisposable
    {
        public IReadOnlyList<ResourceSnapshot> Initial { get; } = initial;

        public ChannelReader<IReadOnlyList<ResourceChange>> Changes => channel.Reader;

        public void Dispose() => hub.Unsubscribe(channel);
    }
}
