using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.MultiControlPlane.Applications;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Logging;

namespace Deployify.MultiControlPlane.Components.Shared;

/// <summary>
/// A page (or the menu) that shows applications and stays up to date over the
/// <see cref="LiveConnection"/>. It only ever gets the applications its user may see.
/// </summary>
public abstract class ApplicationsPage : ComponentBase, IAsyncDisposable
{
    [Inject] protected ApplicationRegistry Registry { get; set; } = default!;

    [Inject] protected LiveConnection Live { get; set; } = default!;

    [Inject] protected TimeProvider Time { get; set; } = default!;

    [Inject] private ILogger<ApplicationsPage> Logger { get; set; } = default!;

    [CascadingParameter] private Task<AuthenticationState>? AuthenticationState { get; set; }

    /// <summary>The signed-in user; null only while signed out.</summary>
    protected Actor? Actor { get; private set; }

    /// <summary>The applications <see cref="Actor"/> may see, by name.</summary>
    protected IReadOnlyList<ApplicationRuntime> Applications { get; private set; } = [];

    protected DateTimeOffset Now => Time.GetUtcNow();

    protected override async Task OnInitializedAsync()
    {
        if (AuthenticationState is not null)
        {
            Actor = Deployify.ControlPlane.Security.Actor.From((await AuthenticationState).User);
        }

        Applications = Registry.VisibleTo(Actor);
        Live.LiveChanged += LiveChanged;
        Live.ApplicationsChanged += ApplicationsChanged;
        Live.SnapshotUpdated += SnapshotUpdated;
        Live.RequestUpdated += RequestUpdated;
        Live.RunOutput += RunOutput;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Connect once the page is interactive: prerendering has no circuit to push to.
        if (firstRender && Actor is not null && RendererInfo.IsInteractive)
        {
            if (Live.IsLive)
            {
                await OnConnectedAsync();
                StateHasChanged();
            }

            await Live.StartAsync(Actor);
        }
    }

    /// <summary>An application was added, changed or removed; <see cref="Applications"/> is up to date.</summary>
    protected virtual Task OnApplicationsChangedAsync() => Task.CompletedTask;

    /// <summary>The hub is connected, now or again: read what may have been missed.</summary>
    protected virtual Task OnConnectedAsync() => Task.CompletedTask;

    protected virtual Task OnSnapshotAsync(string application) => Task.CompletedTask;

    protected virtual Task OnRequestUpdatedAsync(string application, DeploymentRequest request) => Task.CompletedTask;

    protected virtual void OnRunOutput(string application, string environment, string id, RunLine line)
    {
    }

    /// <summary>Reads again which applications there are.</summary>
    protected async Task ReloadApplicationsAsync()
    {
        var now = Registry.VisibleTo(Actor);
        if (!now.SequenceEqual(Applications))
        {
            Applications = now;
            await OnApplicationsChangedAsync();
        }
    }

    private void LiveChanged(bool live) => Update(async () =>
    {
        if (live)
        {
            await ReloadApplicationsAsync();
            await OnConnectedAsync();
        }
    });

    private void ApplicationsChanged() => Update(ReloadApplicationsAsync);

    private void SnapshotUpdated(string application) => Update(() => OnSnapshotAsync(application));

    private void RequestUpdated(string application, DeploymentRequest request) => Update(() => OnRequestUpdatedAsync(application, request));

    private void RunOutput(string application, string environment, string id, RunLine line) => Update(() =>
    {
        OnRunOutput(application, environment, id, line);
        return Task.CompletedTask;
    });

    private void Update(Func<Task> change) => _ = InvokeAsync(async () =>
    {
        try
        {
            await change();
            StateHasChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Updating a page failed");
        }
    });

    public virtual ValueTask DisposeAsync()
    {
        Live.LiveChanged -= LiveChanged;
        Live.ApplicationsChanged -= ApplicationsChanged;
        Live.SnapshotUpdated -= SnapshotUpdated;
        Live.RequestUpdated -= RequestUpdated;
        Live.RunOutput -= RunOutput;
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}

/// <summary>A page about one application, at <c>/apps/{AppId}/…</c>.</summary>
public abstract class ApplicationPage : ApplicationsPage
{
    private string? _loaded;

    [Parameter] public string AppId { get; set; } = "";

    /// <summary>The application; null when there is none with this ID or the user may not see it.</summary>
    protected ApplicationRuntime? App { get; private set; }

    /// <summary>What the page is about besides the application. It loads again when this changes: Blazor keeps the page when only the address does.</summary>
    protected virtual string Subject => "";

    protected override async Task OnParametersSetAsync()
    {
        var subject = AppId + "/" + Subject;
        if (_loaded != subject)
        {
            _loaded = subject;
            App = Registry.Find(Actor, AppId);
            await OnLoadAsync();
        }
    }

    protected virtual Task OnLoadAsync() => Task.CompletedTask;

    protected override async Task OnApplicationsChangedAsync()
    {
        // Changed means replaced, so the page has to let go of the one it had.
        var now = Registry.Find(Actor, AppId);
        if (now != App)
        {
            App = now;
            await OnLoadAsync();
        }
    }

    protected bool IsThis(string application) => App is not null && string.Equals(application, App.Id, StringComparison.OrdinalIgnoreCase);
}
