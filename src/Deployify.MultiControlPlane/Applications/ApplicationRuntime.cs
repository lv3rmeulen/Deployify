using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>
/// One application's own set of the single-application control plane's services: its environments,
/// requests, runs, locks and drift checks. Nothing is shared between two applications, so one that
/// can't be read or whose runs hang doesn't hold up the others.
/// </summary>
public sealed class ApplicationRuntime
{
    private readonly IReadOnlyList<IHostedService> _services;
    private readonly IReadOnlyList<string> _administrators;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Lock _gate = new();
    private Task _starting = Task.CompletedTask;
    private int _changes;
    private bool _retired;

    public ApplicationRuntime(string id, ApplicationOptions application, MultiControlPlaneOptions shared, IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient> hub,
        TimeProvider time, ILoggerFactory loggers, IDeployifyCli? cli = null)
    {
        Id = id;
        Options = application;
        Name = string.IsNullOrWhiteSpace(Options.Name) ? id : Options.Name;
        Settings = shared.For(id, application);
        _administrators = shared.Administrators;
        _logger = loggers.CreateLogger<ApplicationRuntime>();

        var settings = Microsoft.Extensions.Options.Options.Create(Settings);
        var notifier = new HubNotifier(new ApplicationHubContext(id, hub));
        cli ??= new ApplicationCli(Settings, Options.EnvironmentVariables);
        var drift = new DriftReports();

        Catalog = new EnvironmentCatalog(settings, loggers.CreateLogger<EnvironmentCatalog>());
        Snapshots = new SnapshotStore();
        Refresher = new StateRefresher();
        Reader = new SnapshotReader(Catalog, drift, settings, time, loggers.CreateLogger<SnapshotReader>());
        Requests = new RequestService(Catalog, cli, notifier, Refresher, settings, time, loggers.CreateLogger<RequestService>());
        Locks = new LockService(Catalog, Refresher, loggers.CreateLogger<LockService>());

        // In this order: requests load before the first poll, so the first snapshot has the open ones.
        _services =
        [
            Requests,
            new StatePoller(Reader, Snapshots, Refresher, Requests, notifier, settings, loggers.CreateLogger<StatePoller>()),
            new DriftChecker(cli, drift, Refresher, settings, time, loggers.CreateLogger<DriftChecker>())
        ];
    }

    /// <summary>The application's key in the settings, and in its address.</summary>
    public string Id { get; }

    /// <summary>The name shown.</summary>
    public string Name { get; }

    public ApplicationOptions Options { get; }

    /// <summary>True when it was added on the pages, and so can be changed and removed there.</summary>
    public bool IsManaged { get; init; }

    /// <summary>The settings its services run on.</summary>
    public ControlPlaneOptions Settings { get; }

    public EnvironmentCatalog Catalog { get; }

    public SnapshotStore Snapshots { get; }

    public StateRefresher Refresher { get; }

    public SnapshotReader Reader { get; }

    /// <summary>For reading. Make and decide on requests through <see cref="ApplicationRegistry"/>, which first checks that it's safe.</summary>
    public RequestService Requests { get; }

    public LockService Locks { get; }

    public ControlPlaneSnapshot Snapshot => Snapshots.Current;

    /// <summary>True once the stored requests are loaded. Until then nothing may be requested or approved.</summary>
    public bool IsReady { get; private set; }

    /// <summary>Whether <paramref name="actor"/> may see this application: its viewers, deployers and approvers, and administrators.</summary>
    public bool CanView(Actor? actor) => actor is not null && (actor.Matches(_administrators) || AccessPolicy.CanView(actor, Settings));

    // ── changes ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Says that a request is about to be made or decided on. False once the application is being
    /// removed. Follow with <see cref="EndChange"/>.
    /// </summary>
    internal bool TryBeginChange()
    {
        lock (_gate)
        {
            if (_retired)
            {
                return false;
            }

            _changes++;
            return true;
        }
    }

    internal void EndChange()
    {
        lock (_gate)
        {
            _changes--;
        }
    }

    /// <summary>
    /// Stops taking changes, before the application is removed or replaced. False, and nothing
    /// changes, while something is being requested, approved or run: stopping would cut it off.
    /// </summary>
    internal bool TryRetire()
    {
        lock (_gate)
        {
            if (_changes > 0 || Requests.List(limit: int.MaxValue).Any(r => r.Status is RequestStatus.Queued or RequestStatus.Running))
            {
                return false;
            }

            _retired = true;
            return true;
        }
    }

    /// <summary>Takes changes again, when it wasn't removed after all.</summary>
    internal void Unretire()
    {
        lock (_gate)
        {
            _retired = false;
        }
    }

    // ── lifetime ──────────────────────────────────────────────────────────────

    /// <summary>Starts reading its state, without waiting: a backend that doesn't answer only holds up this application.</summary>
    public void Start() => _starting = Task.Run(async () =>
    {
        try
        {
            foreach (var service in _services)
            {
                await service.StartAsync(_stopping.Token);
            }

            IsReady = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Could not start {Application}", Id);
        }
    });

    public async Task StopAsync(CancellationToken ct)
    {
        await _stopping.CancelAsync();
        try
        {
            await _starting.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }

        for (var i = _services.Count - 1; i >= 0; i--)
        {
            await _services[i].StopAsync(ct);
        }
    }
}
