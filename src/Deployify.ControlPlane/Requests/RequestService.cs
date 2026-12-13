using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Requests;

/// <summary>What a person asks for on the new request page.</summary>
public sealed record RequestInput(RequestKind Kind, string Environment, string? FromEnvironment, string? ImageTag,
    string? RolloutId, string? Note);

/// <summary>The request, or why the action was refused.</summary>
public sealed record RequestResult(DeploymentRequest? Request, string? Error, IReadOnlyList<PreviewMessage>? Messages = null)
{
    public static RequestResult Fail(string error, IReadOnlyList<PreviewMessage>? messages = null) => new(null, error, messages);
}

/// <summary>
/// Makes, decides on and runs requests. The requests of every environment are kept in memory for
/// the pages and written through to the environments' state backends. One control plane instance
/// serves a set of environments: runs are queued per environment, and the CLI's own state lock
/// keeps them from clashing with deploys from anywhere else.
/// </summary>
public sealed class RequestService(
    EnvironmentCatalog catalog,
    IDeployifyCli cli,
    HubNotifier notifier,
    StateRefresher refresher,
    IOptions<ControlPlaneOptions> options,
    TimeProvider time,
    ILogger<RequestService> logger) : IHostedService
{
    /// <summary>How many requests per environment are loaded at startup.</summary>
    public const int LoadedPerEnvironment = 200;

    private readonly ConcurrentDictionary<string, DeploymentRequest> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<RunLine>> _liveLogs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Task, bool> _runs = new();
    private readonly CancellationTokenSource _stopping = new();

    // ── queries ───────────────────────────────────────────────────────────────

    /// <summary>The request, with its output so far while it runs.</summary>
    public DeploymentRequest? Get(string environment, string id)
    {
        if (!_requests.TryGetValue(Key(environment, id), out var request))
        {
            return null;
        }

        if (_liveLogs.TryGetValue(Key(environment, id), out var log))
        {
            lock (log)
            {
                return request with { Log = [.. log] };
            }
        }

        return request;
    }

    /// <summary>Requests newest first, all environments or one.</summary>
    public IReadOnlyList<DeploymentRequest> List(string? environment = null, int limit = 100)
        => [.. _requests.Values
            .Where(r => environment is null || string.Equals(r.Environment, environment, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.RequestedAt)
            .Take(limit)];

    /// <summary>The request a release record links to with its run URL.</summary>
    public DeploymentRequest? FindByUrl(string? url)
        => url is null ? null : _requests.Values.FirstOrDefault(r => string.Equals(r.Url, url, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<RequestSummary> OpenSummaries()
        => [.. _requests.Values
            .Where(r => r.IsOpen)
            .OrderBy(r => r.RequestedAt)
            .Select(Summary)];

    public static RequestSummary Summary(DeploymentRequest r)
        => new(r.Id, r.Environment, r.Kind.ToString(), r.Describe(), r.Status.ToString(), r.RequestedBy, r.RequestedAt,
            r.Decisions.Count(d => d.Approved), r.RequiredApprovals) { RequestedById = r.RequestedById };

    // ── actions ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Previews the request with the CLI and stores it when the preview says it can work. One that
    /// needs no approval starts right away.
    /// </summary>
    /// <param name="baseUrl">The address the request was made from, for its link when <see cref="ControlPlaneOptions.PublicUrl"/> isn't set.</param>
    public async Task<RequestResult> CreateAsync(Actor actor, RequestInput input, string baseUrl, CancellationToken ct = default)
    {
        if (await catalog.FindAsync(input.Environment, ct) is not { } environment)
        {
            return RequestResult.Fail($"There is no environment '{input.Environment}' in deployify-state.json.");
        }

        if (!AccessPolicy.CanRequest(actor, environment.Policy))
        {
            return RequestResult.Fail(environment.Policy.IsViewOnly
                ? $"{environment.Name} is view-only here: it has no rules under ControlPlane:Environments:{environment.Name}."
                : $"You may not make requests for {environment.Name}.");
        }

        string? from = null;
        if (input.Kind == RequestKind.Promote)
        {
            var fromName = string.IsNullOrWhiteSpace(input.FromEnvironment) ? environment.Policy.PromoteFrom : input.FromEnvironment.Trim();
            if (fromName is null || await catalog.FindAsync(fromName, ct) is not { } source)
            {
                return RequestResult.Fail(fromName is null
                    ? $"Choose the environment to promote from (or set ControlPlane:Environments:{environment.Name}:PromoteFrom)."
                    : $"There is no environment '{fromName}' to promote from.");
            }

            if (string.Equals(source.Name, environment.Name, StringComparison.OrdinalIgnoreCase))
            {
                return RequestResult.Fail("An environment can't be promoted to itself.");
            }

            from = source.Name;
        }

        var tag = string.IsNullOrWhiteSpace(input.ImageTag) ? null : input.ImageTag.Trim();
        var rollout = string.IsNullOrWhiteSpace(input.RolloutId) ? null : input.RolloutId.Trim();

        // Both become CLI arguments: refuse anything the CLI could read as an option before it runs.
        if (tag is not null && RequestInputRules.WhyNotImageTag(tag) is { } badTag)
        {
            return RequestResult.Fail(badTag);
        }

        if (rollout is not null && RequestInputRules.WhyNotRolloutId(rollout) is { } badRollout)
        {
            return RequestResult.Fail(badRollout);
        }
        var (preview, error) = await PreviewAsync(input.Kind, environment, from, tag, rollout, ct);
        if (error is not null)
        {
            return RequestResult.Fail(error, preview.Messages);
        }

        var now = time.GetUtcNow();
        var id = RequestStore.NewId(now);
        var root = (options.Value.PublicUrl ?? baseUrl).TrimEnd('/');
        var request = new DeploymentRequest
        {
            Id = id,
            Kind = input.Kind,
            Environment = environment.Name,
            FromEnvironment = from,
            ImageTag = tag ?? (input.Kind == RequestKind.Promote ? preview.ImageTag : null),
            RolloutId = rollout ?? (input.Kind == RequestKind.Rollback ? preview.RolloutId : null),
            RequestedBy = actor.Name,
            RequestedById = actor.Id,
            RequestedAt = now,
            Note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim(),
            Url = $"{root}/requests/{Uri.EscapeDataString(environment.Name)}/{id}",
            RequiredApprovals = Math.Max(0, environment.Policy.RequiredApprovals),
            Preview = preview
        };
        if (request.RequiredApprovals == 0)
        {
            request = request with { Status = RequestStatus.Queued };
        }

        await using (var state = catalog.Open(environment))
        {
            await RequestStore.CreateAsync(state, request, ct);
        }

        await PublishAsync(request);
        if (request.Status == RequestStatus.Queued)
        {
            StartRun(request);
        }

        return new RequestResult(request, null);
    }

    /// <summary>Approves or rejects a pending request. The approval that completes it starts the run.</summary>
    public async Task<RequestResult> DecideAsync(Actor actor, string environmentName, string id, bool approve, string? note,
        CancellationToken ct = default)
    {
        if (await catalog.FindAsync(environmentName, ct) is not { } environment)
        {
            return RequestResult.Fail($"There is no environment '{environmentName}'.");
        }

        string? refused = null;
        DeploymentRequest? updated;
        await using (var state = catalog.Open(environment))
        {
            updated = await RequestStore.UpdateAsync(state, id, current =>
            {
                refused = AccessPolicy.WhyNotDecide(actor, current, environment.Policy);
                if (refused is not null)
                {
                    return null;
                }

                var now = time.GetUtcNow();
                var next = current with
                {
                    Decisions = [.. current.Decisions, new Decision(actor.Name, approve, now, string.IsNullOrWhiteSpace(note) ? null : note.Trim()) { ById = actor.Id }]
                };
                return !approve
                    ? next with { Status = RequestStatus.Rejected, FinishedAt = now }
                    : AccessPolicy.IsApproved(next) ? next with { Status = RequestStatus.Queued } : next;
            }, ct);
        }

        if (updated is null)
        {
            return RequestResult.Fail("The request doesn't exist.");
        }

        if (refused is not null)
        {
            return RequestResult.Fail(refused);
        }

        await PublishAsync(updated);
        if (updated.Status == RequestStatus.Queued)
        {
            StartRun(updated);
        }

        return new RequestResult(updated, null);
    }

    /// <summary>Withdraws a request that hasn't started.</summary>
    public async Task<RequestResult> CancelAsync(Actor actor, string environmentName, string id, CancellationToken ct = default)
    {
        if (await catalog.FindAsync(environmentName, ct) is not { } environment)
        {
            return RequestResult.Fail($"There is no environment '{environmentName}'.");
        }

        var allowed = true;
        DeploymentRequest? updated;
        await using (var state = catalog.Open(environment))
        {
            updated = await RequestStore.UpdateAsync(state, id, current =>
            {
                allowed = AccessPolicy.CanCancel(actor, current, environment.Policy);
                return allowed
                    ? current with { Status = RequestStatus.Cancelled, FinishedAt = time.GetUtcNow(), Error = $"Cancelled by {actor.Name}." }
                    : null;
            }, ct);
        }

        if (updated is null)
        {
            return RequestResult.Fail("The request doesn't exist.");
        }

        if (!allowed)
        {
            return RequestResult.Fail("Only the requester or an approver can cancel a request, and only before it starts.");
        }

        await PublishAsync(updated);
        return new RequestResult(updated, null);
    }

    // ── preview ───────────────────────────────────────────────────────────────

    private async Task<(Preview Preview, string? Error)> PreviewAsync(RequestKind kind, CatalogEnvironment environment,
        string? from, string? tag, string? rollout, CancellationToken ct)
    {
        var commands = CliCommands.ForPreview(kind, environment.Name, from, tag, environment.Policy, rollout);
        var results = await Task.WhenAll(commands.Select(args => cli.RunAsync(args, timeout: TimeSpan.FromMinutes(5), ct: ct)));
        var preview = new Preview { At = time.GetUtcNow() };
        var messages = new List<PreviewMessage>();

        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i][0];
            var result = results[i];
            if (CliCommands.Envelope(result.Stdout) is not { } envelope)
            {
                var why = string.IsNullOrWhiteSpace(result.Stderr) ? $"exit code {result.ExitCode}" : result.Stderr.Trim();
                return (preview with { Messages = messages }, $"deployify {command} gave no JSON output: {why}");
            }

            messages.AddRange(CliCommands.Messages(envelope, command));
            if (CliCommands.Fingerprint(envelope) is { } fingerprint)
            {
                preview = preview with
                {
                    Fingerprints = new Dictionary<string, string>(preview.Fingerprints) { [command] = fingerprint }
                };
            }

            switch (command)
            {
                case "promote":
                    preview = preview with { ImageTag = CliCommands.PromoteTag(envelope), Images = CliCommands.PromoteImages(envelope) };
                    break;
                case "plan":
                    preview = preview with { Plan = CliCommands.Plan(envelope) };
                    break;
                case "rollback" when CliCommands.Rollback(envelope) is { } rollback:
                    preview = preview with
                    {
                        RolloutId = rollback.RolloutId, RolloutState = rollback.State, RolloutStartedAt = rollback.StartedAt,
                        Restores = rollback.Services, NewerRollouts = rollback.NewerRollouts,
                        SignaturesVerified = rollback.SignaturesVerified
                    };
                    break;
            }
        }

        preview = preview with { Messages = messages };
        var failed = messages.FirstOrDefault(m => m.Severity == "error");
        if (failed is not null || results.Any(r => !r.Ok))
        {
            return (preview, failed is null
                ? $"The preview failed: {string.Join("; ", results.Where(r => !r.Ok).Select(r => r.Stderr.Trim()).Where(s => s.Length > 0).DefaultIfEmpty("a command failed"))}"
                : $"The preview found a problem: {failed.Text}");
        }

        // The run is held to these; without them it couldn't be.
        if (commands.Select(c => c[0]).FirstOrDefault(c => !preview.Fingerprints.ContainsKey(c)) is { } unpinned)
        {
            return (preview, $"deployify {unpinned} reported no fingerprint, so the run couldn't be held to this preview. " +
                             "The control plane needs a Deployify CLI that reports one.");
        }

        if (preview.Images.FirstOrDefault(i => i.Problem is not null) is { } problem)
        {
            return (preview, $"{problem.Service} can't be promoted: {problem.Problem}");
        }

        if (kind == RequestKind.Rollback && preview.RolloutId is null)
        {
            return (preview, $"{environment.Name} has no recorded rollout to roll back.");
        }

        if (kind == RequestKind.Rollback && preview.Restores.Count == 0)
        {
            return (preview, $"Rollout {preview.RolloutId} has nothing left to roll back.");
        }

        return (preview, null);
    }

    // ── runs ──────────────────────────────────────────────────────────────────

    private void StartRun(DeploymentRequest request)
    {
        var run = Task.Run(() => RunAsync(request));
        _runs[run] = true;
        _ = run.ContinueWith(t => _runs.TryRemove(t, out _), TaskScheduler.Default);
    }

    internal async Task RunAsync(DeploymentRequest request)
    {
        var key = Key(request.Environment, request.Id);
        var gate = _gates.GetOrAdd(request.Environment, _ => new SemaphoreSlim(1, 1));
        var log = new List<RunLine>();
        var steps = new List<RunStep>();
        var ct = _stopping.Token;
        var entered = false;
        try
        {
            await gate.WaitAsync(ct);
            entered = true;
            if (await catalog.FindAsync(request.Environment, ct) is not { } environment)
            {
                await FinishAsync(request, RequestStatus.Failed, $"{request.Environment} is no longer in deployify-state.json.", steps, log);
                return;
            }

            _liveLogs[key] = log;
            request = await SaveAsync(environment, request.Id, r => r with { Status = RequestStatus.Running, StartedAt = time.GetUtcNow() }) ?? request;

            var variables = new Dictionary<string, string>
            {
                // The release records say who asked, and link back here.
                ["DEPLOYIFY_ACTOR"] = request.RequestedBy
            };
            if (request.Url is not null)
            {
                variables["DEPLOYIFY_RUN_URL"] = request.Url;
            }

            string? error = null;
            foreach (var args in CliCommands.ForRun(request, environment.Policy))
            {
                var command = cli.Describe(args);
                var started = time.GetUtcNow();
                steps.Add(new RunStep(command, null, started, null));
                request = await SaveAsync(environment, request.Id, r => r with { Steps = [.. steps] }) ?? request;
                Append(request, log, new RunLine(started, "$ " + command, false));

                var current = request;
                var result = await cli.RunAsync(args, variables,
                    line => Append(current, log, new RunLine(time.GetUtcNow(), line.Text, line.IsError)), ct: ct);
                steps[^1] = steps[^1] with { ExitCode = result.ExitCode, FinishedAt = time.GetUtcNow() };
                if (!result.Ok)
                {
                    error = $"'{command}' failed with exit code {result.ExitCode}.";
                    break;
                }
            }

            await FinishAsync(request, error is null ? RequestStatus.Succeeded : RequestStatus.Failed, error, steps, log);
        }
        catch (OperationCanceledException)
        {
            await FinishAsync(request, RequestStatus.Failed, "The control plane stopped during the run; check the environment and request it again.", steps, log);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The run of {Request} failed", request.Id);
            await FinishAsync(request, RequestStatus.Failed, ex.Message, steps, log);
        }
        finally
        {
            _liveLogs.TryRemove(key, out _);
            if (entered)
            {
                gate.Release();
            }

            refresher.RequestRefresh();
        }
    }

    private async Task FinishAsync(DeploymentRequest request, RequestStatus status, string? error, List<RunStep> steps, List<RunLine> log)
    {
        List<RunLine> lines;
        lock (log)
        {
            lines = [.. log];
        }

        try
        {
            if (await catalog.FindAsync(request.Environment) is { } environment)
            {
                await SaveAsync(environment, request.Id, r => r with
                {
                    Status = status,
                    Error = error,
                    FinishedAt = time.GetUtcNow(),
                    Steps = [.. steps],
                    Log = lines
                });
            }
        }
        catch (Exception ex)
        {
            // The run happened; only its record is missing.
            logger.LogError(ex, "Could not record the end of request {Request}", request.Id);
        }
    }

    private async Task<DeploymentRequest?> SaveAsync(CatalogEnvironment environment, string id, Func<DeploymentRequest, DeploymentRequest> change)
    {
        DeploymentRequest? updated;
        await using (var state = catalog.Open(environment))
        {
            updated = await RequestStore.UpdateAsync(state, id, change);
        }

        if (updated is not null)
        {
            await PublishAsync(updated);
        }

        return updated;
    }

    private void Append(DeploymentRequest request, List<RunLine> log, RunLine line)
    {
        lock (log)
        {
            log.Add(line);
        }

        Forget(notifier.RunOutputAsync(request, line));
    }

    private async Task PublishAsync(DeploymentRequest request)
    {
        _requests[Key(request.Environment, request.Id)] = request;
        refresher.RequestRefresh();
        try
        {
            await notifier.RequestAsync(request);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not send the update of request {Request}", request.Id);
        }
    }

    private void Forget(Task task)
        => task.ContinueWith(t => logger.LogDebug(t.Exception, "A hub message failed"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private static string Key(string environment, string id) => environment.ToLowerInvariant() + "/" + id;

    // ── lifetime ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Loads the stored requests. One still marked queued or running was cut off by a restart:
    /// it is marked failed rather than started again, since what happened on the target is unknown.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<CatalogEnvironment> environments;
        try
        {
            environments = await catalog.GetAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not read the environments; requests made before this start aren't loaded");
            return;
        }

        foreach (var environment in environments)
        {
            try
            {
                await using var state = catalog.Open(environment);
                foreach (var request in await RequestStore.ListAsync(state, LoadedPerEnvironment, cancellationToken))
                {
                    var loaded = request;
                    if (request.Status is RequestStatus.Running or RequestStatus.Queued)
                    {
                        loaded = await RequestStore.UpdateAsync(state, request.Id, r => r.Status is RequestStatus.Running or RequestStatus.Queued
                            ? r with
                            {
                                Status = RequestStatus.Failed,
                                FinishedAt = time.GetUtcNow(),
                                Error = "The control plane restarted before this run finished; check the environment and request it again."
                            }
                            : null, cancellationToken) ?? request;
                    }

                    _requests[Key(loaded.Environment, loaded.Id)] = loaded;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not load the requests of {Environment}", environment.Name);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        try
        {
            await Task.WhenAll(_runs.Keys).WaitAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // Shutdown timed out: the runs' processes are killed with the host.
        }
    }
}
