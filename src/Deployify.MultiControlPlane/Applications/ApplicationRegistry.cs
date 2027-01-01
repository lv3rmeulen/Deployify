using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Deployify.Core.Services;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>An environment found in a folder's <c>deployify-state.json</c>.</summary>
public sealed record FoundEnvironment(string Name, string Target);

/// <summary>
/// The applications, and the only way to change something in one: every request, approval and lock
/// release goes through here, which refuses it while two applications share a state location.
/// Administrators add, change and remove applications here too.
/// </summary>
public sealed class ApplicationRegistry : IHostedService
{
    private readonly MultiControlPlaneOptions _options;
    private readonly ApplicationsFile _file;
    private readonly ApplicationAudience _audience;
    private readonly Func<string, ApplicationOptions, bool, ApplicationRuntime> _create;
    private readonly ILogger<ApplicationRegistry> _logger;
    private readonly SemaphoreSlim _changing = new(1, 1);
    private IReadOnlyList<ApplicationRuntime> _all = [];

    public ApplicationRegistry(IOptions<MultiControlPlaneOptions> options, IHubContext<MultiControlPlaneHub, IMultiControlPlaneClient> hub,
        ApplicationAudience audience, TimeProvider time, ILoggerFactory loggers)
        : this(options.Value, audience,
            (id, application, managed) => new ApplicationRuntime(id, application, options.Value, hub, time, loggers) { IsManaged = managed },
            loggers.CreateLogger<ApplicationRegistry>())
    {
    }

    internal ApplicationRegistry(MultiControlPlaneOptions options, ApplicationAudience audience,
        Func<string, ApplicationOptions, bool, ApplicationRuntime> create, ILogger<ApplicationRegistry> logger)
    {
        _options = options;
        _file = new ApplicationsFile(options.ApplicationsFile);
        _audience = audience;
        _create = create;
        _logger = logger;
        All = Sorted(options.Applications.Select(a => create(a.Key, a.Value, false)));
    }

    /// <summary>Every application, by name, whoever asks. Pages use <see cref="VisibleTo"/>.</summary>
    public IReadOnlyList<ApplicationRuntime> All
    {
        get => Volatile.Read(ref _all);
        private set => Volatile.Write(ref _all, value);
    }

    public IReadOnlyList<ApplicationRuntime> VisibleTo(Actor? actor) => [.. All.Where(a => a.CanView(actor))];

    /// <summary>The application, or null when there is none or <paramref name="actor"/> may not see it: a page can't tell which.</summary>
    public ApplicationRuntime? Find(Actor? actor, string? id) => Get(id) is { } app && app.CanView(actor) ? app : null;

    /// <summary>Whether <paramref name="actor"/> may add, change and remove applications.</summary>
    public bool IsAdministrator(Actor? actor) => actor is not null && actor.Matches(_options.Administrators);

    private ApplicationRuntime? Get(string? id) => All.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ApplicationRuntime> Sorted(IEnumerable<ApplicationRuntime> applications)
        => [.. applications.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)];

    // ── requests ──────────────────────────────────────────────────────────────

    /// <param name="baseUrl">The address the request was made from, for its link when <c>PublicUrl</c> isn't set.</param>
    public Task<RequestResult> CreateAsync(Actor actor, string application, RequestInput input, string baseUrl, CancellationToken ct = default)
        => ActAsync(actor, application, app => app.Requests.CreateAsync(actor, input, MultiControlPlaneOptions.ApplicationUrl(baseUrl, app.Id), ct), ct);

    public Task<RequestResult> DecideAsync(Actor actor, string application, string environment, string id, bool approve, string? note,
        CancellationToken ct = default)
        // Rejecting changes nothing on a target, so it's always possible.
        => ActAsync(actor, application, app => app.Requests.DecideAsync(actor, environment, id, approve, note, ct), ct, changesTarget: approve);

    public Task<RequestResult> CancelAsync(Actor actor, string application, string environment, string id, CancellationToken ct = default)
        => ActAsync(actor, application, app => app.Requests.CancelAsync(actor, environment, id, ct), ct, changesTarget: false);

    /// <summary>Releases a lock a run left behind. Null when released, otherwise why not.</summary>
    public async Task<string?> ReleaseLockAsync(Actor actor, string application, string environment, string lockId, CancellationToken ct = default)
    {
        if (Find(actor, application) is not { } app)
        {
            return $"There is no application '{application}'.";
        }

        // With a shared state location the lock may be the other application's.
        return await WhyNotActAsync(app, ct) ?? await app.Locks.ReleaseAsync(actor, environment, lockId, ct);
    }

    private async Task<RequestResult> ActAsync(Actor actor, string application, Func<ApplicationRuntime, Task<RequestResult>> act,
        CancellationToken ct, bool changesTarget = true)
    {
        if (Find(actor, application) is not { } app)
        {
            return RequestResult.Fail($"There is no application '{application}'.");
        }

        if (!app.IsReady)
        {
            return RequestResult.Fail($"{app.Name}'s requests are still being loaded. Try again in a moment.");
        }

        if (!app.TryBeginChange())
        {
            return RequestResult.Fail($"{app.Name} is being changed or removed. Try again in a moment.");
        }

        try
        {
            if (changesTarget && await WhyNotActAsync(app, ct) is { } refused)
            {
                return RequestResult.Fail(refused);
            }

            var result = await act(app);
            return result.Error is null ? result : result with { Error = MultiControlPlaneOptions.Localize(result.Error, app.Id) };
        }
        finally
        {
            app.EndChange();
        }
    }

    /// <summary>Checked before every change, not only at startup: deployify-state.json can change while the app runs.</summary>
    private async Task<string?> WhyNotActAsync(ApplicationRuntime app, CancellationToken ct)
        => (await ConflictsAsync(All, ct)).FirstOrDefault(c => c.Involves(app.Id))?.ToString();

    /// <summary>Applications that share a state location. One whose environments can't be read is left out.</summary>
    private async Task<IReadOnlyList<StateConflict>> ConflictsAsync(IEnumerable<ApplicationRuntime> among, CancellationToken ct)
    {
        var applications = new List<(string, string, IReadOnlyList<CatalogEnvironment>)>();
        foreach (var app in among)
        {
            try
            {
                applications.Add((app.Id, app.Catalog.Directory, await app.Catalog.GetAsync(ct)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Its own page says so; nothing can be requested in it either.
                _logger.LogDebug(ex, "Could not read the environments of {Application}", app.Id);
            }
        }

        return StateLocations.FindConflicts(applications);
    }

    // ── administration ────────────────────────────────────────────────────────

    private const string NotAnAdministrator = "Only administrators can add, change and remove applications.";

    /// <summary>The environments of the AppHost in <paramref name="directory"/>, or why they can't be read.</summary>
    public async Task<(IReadOnlyList<FoundEnvironment> Environments, string? Error)> InspectAsync(Actor actor, string directory, CancellationToken ct = default)
    {
        if (!IsAdministrator(actor))
        {
            return ([], NotAnAdministrator);
        }

        directory = directory.Trim();
        if (!Path.IsPathFullyQualified(directory))
        {
            return ([], "Give the folder's full path.");
        }

        if (!File.Exists(Path.Combine(directory, StateManager.StateFileName)))
        {
            return ([], Directory.Exists(directory)
                ? $"There is no {StateManager.StateFileName} in that folder. Choose the AppHost's folder, or run 'deployify init' there first."
                : "That folder doesn't exist on the computer the control plane runs on, or it may not read it.");
        }

        try
        {
            var file = await new StateManager().LoadFileAsync(directory, ct);
            var found = EnvironmentCatalog.Order(file, new ControlPlaneOptions());
            return found.Count == 0
                ? ([], $"{StateManager.StateFileName} has no environments that can be deployed.")
                : ([.. found.Select(e => new FoundEnvironment(e.Name, e.Target))], null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>Adds an application and keeps it in the <see cref="ApplicationsFile"/>. Null when added, otherwise why not.</summary>
    public Task<string?> AddAsync(Actor actor, string id, ApplicationOptions application, CancellationToken ct = default)
        => ChangeAsync(actor, async () =>
        {
            if (Get(id) is { } taken)
            {
                return $"There already is an application with the ID '{taken.Id}'. Choose another.";
            }

            if (await WhyNotAsync(actor, id, application, ct) is { } problem)
            {
                return problem;
            }

            var added = _create(id, application, true);
            if ((await ConflictsAsync([.. All, added], ct)).FirstOrDefault(c => c.Involves(id)) is { } conflict)
            {
                return conflict.ToString();
            }

            await SaveAsync([.. All, added], ct);
            added.Start();
            _logger.LogWarning("{Actor} ({ActorId}) added application {Application} in {Directory}", actor.Name, actor.Id, id, application.WorkingDirectory);
            await _audience.ChangedAsync(id, added);
            return null;
        }, ct);

    /// <summary>Changes an application that was added on the pages. Null when changed, otherwise why not.</summary>
    public Task<string?> UpdateAsync(Actor actor, string id, ApplicationOptions application, CancellationToken ct = default)
        => ChangeAsync(actor, async () =>
        {
            if (Get(id) is not { } current || !current.IsManaged)
            {
                return NotManaged(id);
            }

            if (await WhyNotAsync(actor, current.Id, application, ct) is { } problem)
            {
                return problem;
            }

            var changed = _create(current.Id, application, true);
            List<ApplicationRuntime> all = [.. All.Where(a => a != current), changed];
            if ((await ConflictsAsync(all, ct)).FirstOrDefault(c => c.Involves(id)) is { } conflict)
            {
                return conflict.ToString();
            }

            return await ReplaceAsync(current, all, async () =>
            {
                changed.Start();
                _logger.LogWarning("{Actor} ({ActorId}) changed application {Application}", actor.Name, actor.Id, current.Id);
                await _audience.ChangedAsync(current.Id, changed);
            }, ct);
        }, ct);

    /// <summary>
    /// Takes an application off the pages. What it deployed, its state and its stored requests stay as
    /// they are. Null when removed, otherwise why not.
    /// </summary>
    public Task<string?> RemoveAsync(Actor actor, string id, CancellationToken ct = default)
        => ChangeAsync(actor, async () =>
        {
            if (Get(id) is not { } current || !current.IsManaged)
            {
                return NotManaged(id);
            }

            return await ReplaceAsync(current, [.. All.Where(a => a != current)], async () =>
            {
                _logger.LogWarning("{Actor} ({ActorId}) removed application {Application}", actor.Name, actor.Id, current.Id);
                await _audience.ChangedAsync(current.Id, null);
            }, ct);
        }, ct);

    private static string NotManaged(string id)
        => $"'{id}' wasn't added on the pages. Change or remove it in the app's settings ({MultiControlPlaneOptions.Section}:Applications:{id}).";

    private async Task<string?> ChangeAsync(Actor actor, Func<Task<string?>> change, CancellationToken ct)
    {
        if (!IsAdministrator(actor))
        {
            return NotAnAdministrator;
        }

        await _changing.WaitAsync(ct);
        try
        {
            return await change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not write {File}", _file.Path);
            return $"Nothing was changed: the applications can't be saved in {_file.Path} ({ex.Message}).";
        }
        finally
        {
            _changing.Release();
        }
    }

    /// <summary>Stops <paramref name="current"/> and puts <paramref name="all"/> in place, unless something runs in it.</summary>
    private async Task<string?> ReplaceAsync(ApplicationRuntime current, IReadOnlyList<ApplicationRuntime> all, Func<Task> replaced, CancellationToken ct)
    {
        if (!current.TryRetire())
        {
            return $"{current.Name} has a request that is being made, or a run that hasn't finished. Try again when it's done.";
        }

        try
        {
            await SaveAsync(all, ct);
        }
        catch
        {
            current.Unretire();
            throw;
        }

        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            try
            {
                await current.StopAsync(limit.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Application} didn't stop cleanly", current.Id);
            }
        }

        await replaced();
        return null;
    }

    /// <summary>To the file first: what the pages show is what a restart brings back.</summary>
    private async Task SaveAsync(IReadOnlyList<ApplicationRuntime> all, CancellationToken ct)
    {
        await _file.WriteAsync(all.Where(a => a.IsManaged).ToDictionary(a => a.Id, a => a.Options), ct);
        All = Sorted(all);
    }

    private async Task<string?> WhyNotAsync(Actor actor, string id, ApplicationOptions application, CancellationToken ct)
    {
        if (_options.Validate(id, application).ToList() is { Count: > 0 } problems)
        {
            // In the dialog there is only this application.
            return string.Join(" ", problems.Select(p => p.Replace($"{MultiControlPlaneOptions.Section}:Applications:{id}:", "", StringComparison.Ordinal)));
        }

        return (await InspectAsync(actor, application.WorkingDirectory, ct)).Error;
    }

    // ── lifetime ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads the applications that were added on the pages. Refuses to start when one isn't right, or
    /// two applications share a state location. Otherwise starts each on its own.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var added = _file.Read();
        var problems = added.SelectMany(a => All.Any(x => string.Equals(x.Id, a.Key, StringComparison.OrdinalIgnoreCase))
                ? [$"Application '{a.Key}' is in the settings and in {_file.Path}. Take it out of one of them."]
                : _options.Validate(a.Key, a.Value).Select(p => $"{_file.Path}: {p}"))
            .ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }

        All = Sorted([.. All, .. added.Select(a => _create(a.Key, a.Value, true))]);
        if (All.Count == 0 && _options.Administrators.Count == 0)
        {
            throw new InvalidOperationException(
                $"There are no applications, and nobody can add one. List them under {MultiControlPlaneOptions.Section}:Applications, " +
                $"or list who may add them under {MultiControlPlaneOptions.Section}:Administrators.");
        }

        if (await ConflictsAsync(All, cancellationToken) is { Count: > 0 } conflicts)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, conflicts));
        }

        foreach (var app in All)
        {
            app.Start();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(All.Select(app => app.StopAsync(cancellationToken)));
}
