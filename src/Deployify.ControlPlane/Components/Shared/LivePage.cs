using System;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Components.Shared;

/// <summary>
/// A page that keeps itself up to date over the control plane's SignalR hub: it starts from the
/// latest snapshot and redraws when the hub sends a new one, a request changes, or (for pages that
/// watch one) a run prints a line.
/// </summary>
public abstract class LivePage : ComponentBase, IAsyncDisposable
{
    private HubConnection? _hub;

    [Inject] private NavigationManager Navigation { get; set; } = default!;

    [Inject] private HubTokenService Tokens { get; set; } = default!;

    [Inject] private IOptions<ControlPlaneOptions> ControlPlane { get; set; } = default!;

    [Inject] private SnapshotStore Snapshots { get; set; } = default!;

    [Inject] private ILogger<LivePage> Logger { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? AuthenticationState { get; set; }

    /// <summary>The signed-in user; null only while signed out.</summary>
    protected Actor? Actor { get; private set; }

    protected ControlPlaneSnapshot Snapshot { get; private set; } = ControlPlaneSnapshot.Empty;

    /// <summary>True while the hub connection is up.</summary>
    protected bool IsLive { get; private set; }

    protected ControlPlaneOptions Settings => ControlPlane.Value;

    protected HubConnection? Hub => _hub;

    protected override async Task OnInitializedAsync()
    {
        Snapshot = Snapshots.Current;
        if (AuthenticationState is not null)
        {
            Actor = Security.Actor.From((await AuthenticationState).User);
        }

        await OnLoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Connect once the page is interactive: prerendering has no circuit to push to.
        if (!firstRender || Actor is null || !RendererInfo.IsInteractive)
        {
            return;
        }

        var actor = Actor;
        _hub = new HubConnectionBuilder()
            .WithUrl(HubAddress(), o => o.AccessTokenProvider = () => Task.FromResult<string?>(Tokens.Issue(actor)))
            .WithAutomaticReconnect()
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();

        _hub.On<ControlPlaneSnapshot>(nameof(IControlPlaneClient.SnapshotUpdated), snapshot => InvokeAsync(async () =>
        {
            Snapshot = snapshot;
            await OnSnapshotAsync(snapshot);
            StateHasChanged();
        }));
        _hub.On<DeploymentRequest>(nameof(IControlPlaneClient.RequestUpdated), request => InvokeAsync(async () =>
        {
            await OnRequestUpdatedAsync(request);
            StateHasChanged();
        }));
        _hub.On<string, string, RunLine>(nameof(IControlPlaneClient.RunOutput), (environment, id, line) => InvokeAsync(() =>
        {
            OnRunOutput(environment, id, line);
            StateHasChanged();
        }));
        _hub.Reconnecting += _ => SetLive(false);
        _hub.Reconnected += async _ =>
        {
            await SetLive(true);
            await InvokeAsync(OnConnectedAsync);
        };
        _hub.Closed += _ => SetLive(false);

        try
        {
            await _hub.StartAsync();
            IsLive = true;
            Snapshot = await _hub.InvokeAsync<ControlPlaneSnapshot>(nameof(ControlPlaneHub.GetSnapshot));
            await OnConnectedAsync();
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not connect to the control plane hub at {Address}", HubAddress());
            IsLive = false;
        }

        StateHasChanged();
    }

    /// <summary>Loads what the page needs besides the snapshot. Runs before the first render.</summary>
    protected virtual Task OnLoadAsync() => Task.CompletedTask;

    /// <summary>The hub is connected (or reconnected): join groups, reload what may have been missed.</summary>
    protected virtual Task OnConnectedAsync() => Task.CompletedTask;

    protected virtual Task OnSnapshotAsync(ControlPlaneSnapshot snapshot) => Task.CompletedTask;

    protected virtual Task OnRequestUpdatedAsync(DeploymentRequest request) => Task.CompletedTask;

    protected virtual void OnRunOutput(string environment, string id, RunLine line)
    {
    }

    private Task SetLive(bool live) => InvokeAsync(() =>
    {
        IsLive = live;
        StateHasChanged();
    });

    private Uri HubAddress()
    {
        var root = string.IsNullOrWhiteSpace(Settings.HubUrl) ? Navigation.BaseUri : Settings.HubUrl.TrimEnd('/') + "/";
        return new Uri(new Uri(root), ControlPlaneHub.Path.TrimStart('/'));
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }
}
