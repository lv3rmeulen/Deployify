using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.State;

/// <summary>The latest snapshot, for pages that open between polls.</summary>
public sealed class SnapshotStore
{
    private ControlPlaneSnapshot _current = ControlPlaneSnapshot.Empty;

    public ControlPlaneSnapshot Current => Volatile.Read(ref _current);

    public void Set(ControlPlaneSnapshot snapshot) => Volatile.Write(ref _current, snapshot);
}

/// <summary>Asks the poller to read state now instead of at its next tick (after a run, say).</summary>
public sealed class StateRefresher
{
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void RequestRefresh() => _signals.Writer.TryWrite(true);

    internal ValueTask<bool> WaitAsync(CancellationToken ct) => _signals.Reader.WaitToReadAsync(ct);

    internal void Drain()
    {
        while (_signals.Reader.TryRead(out _))
        {
        }
    }
}

/// <summary>
/// Reads deployment state every <see cref="ControlPlaneOptions.PollInterval"/> (or when asked) and
/// pushes the snapshot to every connected page over SignalR when anything in it changed. The CLI,
/// CI jobs and people change state without telling the control plane, so polling is how it learns.
/// </summary>
public sealed class StatePoller(
    SnapshotReader reader,
    SnapshotStore store,
    StateRefresher refresher,
    RequestService requests,
    HubNotifier notifier,
    IOptions<ControlPlaneOptions> options,
    ILogger<StatePoller> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.Value.PollInterval > TimeSpan.Zero ? options.Value.PollInterval : TimeSpan.FromSeconds(15);
        while (!stoppingToken.IsCancellationRequested)
        {
            refresher.Drain();
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reading deployment state failed");
            }

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            wait.CancelAfter(interval);
            try
            {
                await refresher.WaitAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The interval passed.
            }
        }
    }

    public async Task PollAsync(CancellationToken ct)
    {
        var snapshot = (await reader.ReadAsync(ct)) with { OpenRequests = requests.OpenSummaries() };
        var previous = store.Current;
        store.Set(snapshot);
        if (!snapshot.SameAs(previous))
        {
            await notifier.SnapshotAsync(snapshot);
        }
    }
}
