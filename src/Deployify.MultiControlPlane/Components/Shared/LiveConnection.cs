using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.MultiControlPlane.Components.Shared;

/// <summary>
/// A browser tab's connection to the SignalR hub, shared by the menu and the page it shows and kept
/// while going from page to page. It reconnects for as long as the tab is open.
/// </summary>
public sealed class LiveConnection(
    NavigationManager navigation,
    HubTokenService tokens,
    IOptions<MultiControlPlaneOptions> options,
    ILogger<LiveConnection> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private HubConnection? _hub;

    /// <summary>True while the connection is up.</summary>
    public bool IsLive { get; private set; }

    /// <summary>The connection came up or went down. After it came up, whatever was missed has to be read again.</summary>
    public event Action<bool>? LiveChanged;

    /// <summary>An application was added, changed or removed.</summary>
    public event Action? ApplicationsChanged;

    /// <summary>An application's state changed; its <see cref="Applications.ApplicationRuntime.Snapshot"/> has it.</summary>
    public event Action<string>? SnapshotUpdated;

    public event Action<string, DeploymentRequest>? RequestUpdated;

    public event Action<string, string, string, RunLine>? RunOutput;

    /// <summary>Connects, unless it already is. Call only once the page is interactive.</summary>
    public async Task StartAsync(Actor actor)
    {
        await _gate.WaitAsync();
        try
        {
            if (_hub is not null)
            {
                return;
            }

            _hub = new HubConnectionBuilder()
                .WithUrl(Address(), o => o.AccessTokenProvider = () => Task.FromResult<string?>(tokens.Issue(actor)))
                .WithAutomaticReconnect(new KeepTrying())
                .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
                .Build();
            _hub.On(nameof(IMultiControlPlaneClient.ApplicationsChanged), () => ApplicationsChanged?.Invoke());
            _hub.On<string, ControlPlaneSnapshot>(nameof(IMultiControlPlaneClient.SnapshotUpdated), (app, _) => SnapshotUpdated?.Invoke(app));
            _hub.On<string, DeploymentRequest>(nameof(IMultiControlPlaneClient.RequestUpdated), (app, request) => RequestUpdated?.Invoke(app, request));
            _hub.On<string, string, string, RunLine>(nameof(IMultiControlPlaneClient.RunOutput),
                (app, environment, id, line) => RunOutput?.Invoke(app, environment, id, line));
            _hub.Reconnecting += _ => SetLive(false);
            _hub.Reconnected += _ => SetLive(true);
            _hub.Closed += _ => SetLive(false);
        }
        finally
        {
            _gate.Release();
        }

        _ = ConnectAsync(_hub);
    }

    /// <summary>The first connection, which SignalR's own reconnecting doesn't cover.</summary>
    private async Task ConnectAsync(HubConnection hub)
    {
        for (var attempt = 0; !_closing.IsCancellationRequested; attempt++)
        {
            try
            {
                await hub.StartAsync(_closing.Token);
                await SetLive(true);
                return;
            }
            catch (Exception ex) when (!_closing.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not connect to the hub at {Address}", Address());
            }
            catch (Exception)
            {
                return;
            }

            try
            {
                await Task.Delay(KeepTrying.After(attempt), _closing.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Starts getting a request's output as <see cref="RunOutput"/>. Returns it with its output so far; null when there is none.</summary>
    public async Task<DeploymentRequest?> WatchAsync(string application, string environment, string id)
        => _hub is { State: HubConnectionState.Connected } hub
            ? await hub.InvokeAsync<DeploymentRequest?>(nameof(MultiControlPlaneHub.WatchRequest), application, environment, id)
            : null;

    public async Task UnwatchAsync(string application, string environment, string id)
    {
        if (_hub is { State: HubConnectionState.Connected } hub)
        {
            await hub.InvokeAsync(nameof(MultiControlPlaneHub.UnwatchRequest), application, environment, id);
        }
    }

    private Task SetLive(bool live)
    {
        IsLive = live;
        LiveChanged?.Invoke(live);
        return Task.CompletedTask;
    }

    private Uri Address()
    {
        var root = string.IsNullOrWhiteSpace(options.Value.HubUrl) ? navigation.BaseUri : options.Value.HubUrl.TrimEnd('/') + "/";
        return new Uri(new Uri(root), MultiControlPlaneHub.Path.TrimStart('/'));
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }
    }

    private sealed class KeepTrying : IRetryPolicy
    {
        public static TimeSpan After(long attempt) => TimeSpan.FromSeconds(Math.Min(30, 1 << (int)Math.Min(attempt, 5)));

        public TimeSpan? NextRetryDelay(RetryContext retryContext) => After(retryContext.PreviousRetryCount);
    }
}
