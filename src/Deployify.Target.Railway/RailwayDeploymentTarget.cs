using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Railway;

/// <summary>
/// Deploys an Aspire app into one Railway environment: projects and containers become services
/// running images (with a volume, public TCP proxies and domains where the AppHost asks for them),
/// and Postgres, MySQL, MongoDB and Redis containers become Railway databases.
///
/// Output: <c>{outputDir}/railway.{environment}.json</c>, the resources with secret values masked.
///
/// Plan builds a Railway change set from the fields Deployify manages and asks Railway to preview
/// it, which also compares secret values Deployify can't read. Apply sends the previewed change set
/// as Deployify's IaC partial, guarded by the environment's config etag, then sets up domains and
/// waits for the deployments to finish. The other parts of this class add destroy and prune
/// (<see cref="IResourceLifecycle"/>), health-gated rollouts (<see cref="IRolloutTarget"/>) and
/// <c>deployify logs</c>.
/// </summary>
public sealed partial class RailwayDeploymentTarget(IPublisher publisher, ILogger<RailwayDeploymentTarget> logger) : IDeploymentTarget
{
    public const string Id = "railway";

    private readonly RailwayGenerator _generator = new();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<RailwayToken, IRailwayApi> _clients = new();

    public DeploymentTargetType TargetType { get; } = DeploymentTargetType.Parse(Id);

    public string DisplayName => "Railway";

    /// <summary>Creates the API client for a token; tests swap in a fake.</summary>
    internal Func<RailwayToken, IRailwayApi> ApiFactory { get; init; } = token => new RailwayApi(token);

    /// <summary>Reads environment variables (the token, registry credentials); replaceable in tests.</summary>
    internal Func<string, string?> GetVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>How often apply, rollouts and followed logs check on Railway.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The current time; tests fix it.</summary>
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        if (cfg.ReadToken(GetVariable) is not { } token)
        {
            return (false, MissingToken(cfg));
        }

        var error = await Client(token).PingAsync(token.IsProjectToken ? null : cfg.ProjectId, ct);
        return (error is null, error);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        foreach (var problem in app.Problems)
        {
            logger.LogWarning("{Problem}", problem);
        }

        return [await RailwayGenerator.WriteAsync(app, cfg, outputDirectory, ct)];
    }

    // ── Validate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        var path = await RailwayGenerator.WriteAsync(app, cfg, outputDirectory, ct);
        var errors = new List<string>(app.Problems);
        errors.AddRange(app.Unresolved.Select(u => $"unresolved placeholder {u}"));

        // Railway's own check needs the API; without a token the local checks are all there is.
        if (errors.Count == 0 && cfg.ReadToken(GetVariable) is not null)
        {
            try
            {
                var plan = await PlanChangesAsync(app, cfg, ct);
                errors.AddRange(plan.Errors);
                errors.AddRange(plan.Local.Blocked.Select(b => $"{b.Key}: {b.Value}."));
            }
            catch (InvalidOperationException ex)
            {
                // The project or environment the config names isn't usable; that is what validate is for.
                errors.Add(ex.Message);
            }
            catch (Exception ex) when (ex is RailwayApiException or System.Net.Http.HttpRequestException)
            {
                logger.LogWarning("Railway couldn't check the change set ({Message}); only the local checks ran.", ex.Message);
            }
        }
        else if (errors.Count == 0)
        {
            logger.LogInformation("{Variable} isn't set, so only the local checks ran; Railway didn't check the change set.", cfg.TokenVariable);
        }

        return [new ValidationResult { ArtifactName = path, Errors = errors }];
    }

    // ── Plan ──────────────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        await RailwayGenerator.WriteAsync(app, cfg, outputDirectory, ct);

        var plan = await PlanChangesAsync(app, cfg, ct);
        ThrowOnErrors(plan.Errors);
        Report(plan);
        return PlanResult.FromDiff(Collapse(plan.Entries));
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        await RailwayGenerator.WriteAsync(app, cfg, outputDirectory, ct);

        var plan = await PlanChangesAsync(app, cfg, ct);
        if (plan.Scope.EnvironmentId is null)
        {
            var created = await plan.Api.CreateEnvironmentAsync(plan.Scope.ProjectId, cfg.EffectiveEnvironment, ct);
            logger.LogInformation("Created Railway environment '{Environment}' (ephemeral).", created.Name);
            ForgetScope(cfg);
            app = await GenerateCheckedAsync(manifest, config, cfg, ct);
            plan = await PlanChangesAsync(app, cfg, ct);
        }

        CheckCanApply(plan);
        foreach (var note in plan.Local.Notes)
        {
            logger.LogWarning("{Note}", note);
        }

        var api = plan.Api;
        var envId = plan.Live.Snapshot.Id;
        var before = (await api.ListLatestDeploymentsAsync(envId, ct)).ToDictionary(d => d.ServiceName, StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);

        // Twice at most: a bucket created by the first pass has credentials only afterward, and the
        // services that use it get them in the second.
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass > 0)
            {
                if (!plan.PendingBuckets)
                {
                    break;
                }

                app = await GenerateCheckedAsync(manifest, config, cfg, ct);
                plan = await PlanChangesAsync(app, cfg, ct);
                CheckCanApply(plan);
            }

            if (plan.Previewed.Count > 0 || plan.Local.NeedsClaim)
            {
                var changeSet = (JsonObject)plan.Local.ChangeSet.DeepClone();
                changeSet["changes"] = plan.Previewed.DeepClone();
                await ApplyChangeSetAsync(api, envId, changeSet, plan.Live.Snapshot.ConfigEtag, cfg, ct);
                changed.UnionWith(ChangedServices(plan.Previewed, app));
            }
            else if (pass == 0)
            {
                logger.LogInformation("Railway environment '{Environment}' already matches the app.", plan.Live.Snapshot.Name);
            }
        }

        await SetUpDomainsAsync(api, plan, app, null, ct);
        var outcomes = await WaitForDeploymentsAsync(api, envId, changed, before, cfg, ct);

        return
        [
            .. app.Deployables.Select(r =>
            {
                var outcome = outcomes.GetValueOrDefault(r.Name);
                return new DeploymentResult
                {
                    ServiceName = r.Name,
                    DeploymentId = outcome.DeploymentId ?? before.GetValueOrDefault(r.Name)?.DeploymentId,
                    Success = outcome.Error is null,
                    Error = outcome.Error
                };
            })
        ];
    }

    /// <summary>Refuses to apply on top of staged changes, or to touch what Deployify doesn't own.</summary>
    private static void CheckCanApply(PlannedChanges plan)
    {
        ThrowOnErrors(plan.Errors);
        if (plan.StagedPatch is not null)
        {
            throw new InvalidOperationException(
                $"Railway environment '{plan.Live.Snapshot.Name}' has staged changes that aren't deployed yet. " +
                "Deploy or discard them in the Railway dashboard first: Deployify won't apply on top of changes it didn't make.");
        }

        if (plan.Local.Blocked.Count > 0)
        {
            throw new InvalidOperationException(
                "Deployify can't deploy to Railway as things stand:" + Environment.NewLine +
                string.Join(Environment.NewLine, plan.Local.Blocked.Select(b => $"  - {b.Key}: {b.Value}.")));
        }
    }

    /// <summary>The services and databases a change set redeploys: a volume's change redeploys its service; buckets don't deploy.</summary>
    private static IEnumerable<string> ChangedServices(JsonArray changes, GeneratedRailwayApp app)
    {
        var volumeOwners = app.Resources.Where(r => r.VolumeName is not null).ToDictionary(r => r.VolumeName!, r => r.Name, StringComparer.Ordinal);
        foreach (var change in changes.OfType<JsonObject>())
        {
            var address = change["address"]?.GetValue<string>() ?? "";
            var dot = address.IndexOf('.');
            var (type, name) = dot > 0 ? (address[..dot], address[(dot + 1)..]) : ("", address);
            if (type is "service" or "database")
            {
                yield return name;
            }
            else if (type == "volume" && volumeOwners.TryGetValue(name, out var owner))
            {
                yield return owner;
            }
        }
    }

    private async Task ApplyChangeSetAsync(
        IRailwayApi api, string envId, JsonObject changeSet, string etag, RailwayTargetConfig cfg, CancellationToken ct)
    {
        RailwayApplyResult result;
        try
        {
            result = await api.ApplyChangeSetAsync(envId, changeSet, etag, "Deployify apply", ct);
        }
        catch (RailwayApiException ex)
        {
            throw new InvalidOperationException(
                $"Railway rejected the change set: {ex.Message}. If the environment changed while Deployify was planning, run apply again.", ex);
        }

        var deadline = Now().AddMinutes(cfg.DeployTimeoutMinutes);
        while (!result.IsFinished && Now() < deadline)
        {
            await Task.Delay(PollInterval, ct);
            result = await api.GetChangeSetApplyAsync(envId, result.Id, ct);
        }

        switch (result.Status)
        {
            case "applied":
                logger.LogInformation("Railway applied the change set ({Count} change(s)).", changeSet["changes"]!.AsArray().Count);
                return;
            case "applying":
                throw new TimeoutException(
                    $"Railway was still applying the change set after {cfg.DeployTimeoutMinutes} minutes; it may still finish. Check the environment in Railway.");
            case "staged":
                throw new InvalidOperationException(
                    "Railway staged the changes instead of deploying them" +
                    (result.StagedPatchId is null ? "" : $" (patch {result.StagedPatchId})") +
                    ". Deploy them from the Railway dashboard, or discard them and run apply again.");
            default:
                var failed = result.FailedChanges;
                throw new InvalidOperationException(
                    $"Railway's apply ended as {result.Status}" +
                    (failed.Count > 0 ? $"; these changes failed: {string.Join(", ", failed)}." : "."));
        }
    }

    /// <summary>
    /// Generates a Railway domain for each public service that has none, and adds the custom
    /// domains that are missing, saying which DNS records each still needs. Only for
    /// <paramref name="only"/> when it's given.
    /// </summary>
    private async Task SetUpDomainsAsync(IRailwayApi api, PlannedChanges plan, GeneratedRailwayApp app, string? only, CancellationToken ct)
    {
        var wanted = plan.Local.MissingDomains.Concat(plan.MissingCustomDomains.Keys).Where(n => only is null || n == only).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        // Services created by this apply have IDs only now.
        var services = (await api.ListServicesAsync(plan.Scope.ProjectId, ct)).ToDictionary(s => s.Name, StringComparer.Ordinal);
        foreach (var name in wanted.Distinct())
        {
            var resource = app.Resources.First(r => r.Name == name);
            if (!services.TryGetValue(name, out var service))
            {
                logger.LogWarning("{Service} isn't in the Railway project yet, so it has no domain. Run apply again.", name);
                continue;
            }

            if (plan.Local.MissingDomains.Contains(name))
            {
                var domain = await api.CreateServiceDomainAsync(plan.Live.Snapshot.Id, service.Id, resource.PublicPort!.Value, ct);
                logger.LogInformation("{Service} is public at https://{Domain}.", name, domain);
            }

            foreach (var custom in plan.MissingCustomDomains.GetValueOrDefault(name) ?? [])
            {
                var created = await api.CreateCustomDomainAsync(
                    plan.Scope.ProjectId, plan.Live.Snapshot.Id, service.Id, custom, resource.PublicPort!.Value, ct);
                logger.LogInformation("{Service} answers at https://{Domain} once its DNS records are in place{Records}", name, custom,
                    created.PendingDnsRecords.Count == 0 ? "." : ": " + string.Join("; ", created.PendingDnsRecords));
            }
        }
    }

    private async Task<Dictionary<string, (string? DeploymentId, string? Error)>> WaitForDeploymentsAsync(
        IRailwayApi api, string envId, IReadOnlySet<string> changed, IReadOnlyDictionary<string, RailwayDeployment> before,
        RailwayTargetConfig cfg, CancellationToken ct)
    {
        var outcomes = new Dictionary<string, (string?, string?)>(StringComparer.Ordinal);
        if (changed.Count == 0)
        {
            return outcomes;
        }

        var deadline = Now().AddMinutes(cfg.DeployTimeoutMinutes);
        var latest = new Dictionary<string, RailwayDeployment>(StringComparer.Ordinal);
        var reported = new Dictionary<string, string?>(StringComparer.Ordinal);
        while (true)
        {
            foreach (var deployment in await api.ListLatestDeploymentsAsync(envId, ct))
            {
                if (!changed.Contains(deployment.ServiceName))
                {
                    continue;
                }

                // Only a deployment the apply started counts; the one from before may still be listed for a moment.
                var isNew = deployment.DeploymentId is not null &&
                            deployment.DeploymentId != before.GetValueOrDefault(deployment.ServiceName)?.DeploymentId;
                if (isNew)
                {
                    latest[deployment.ServiceName] = deployment;
                    if (reported.GetValueOrDefault(deployment.ServiceName) != deployment.Status)
                    {
                        logger.LogInformation("{Service}: {Status}", deployment.ServiceName, deployment.Status);
                        reported[deployment.ServiceName] = deployment.Status;
                    }
                }
            }

            var pending = changed.Where(name => !latest.TryGetValue(name, out var d) || !(d.Succeeded || d.Failed)).ToList();
            if (pending.Count == 0 || Now() >= deadline)
            {
                foreach (var name in changed)
                {
                    outcomes[name] = latest.TryGetValue(name, out var d)
                        ? d.Succeeded ? (d.DeploymentId, null)
                        : d.Failed ? (d.DeploymentId, $"deployment {d.DeploymentId} ended as {d.Status}. See the service's deployments in Railway.")
                        : (d.DeploymentId, $"deployment {d.DeploymentId} was still {d.Status} after {cfg.DeployTimeoutMinutes} minutes; it may still finish.")
                        : (null, $"no new deployment appeared within {cfg.DeployTimeoutMinutes} minutes. Check the service in Railway.");
                }

                return outcomes;
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
    {
        if (manifest.Resources.Values.Any(r => r.IsDeployable && r.IsBuiltImage) && string.IsNullOrWhiteSpace(config.ContainerRegistry))
        {
            throw new InvalidOperationException(
                "Set ContainerRegistry to a registry Railway can pull from (for example ghcr.io/<owner>) so it can run the images Deployify builds. " +
                "For a private registry, also set TargetConfig.railway.RegistryCredentialsVariable.");
        }

        return publisher.PublishAsync(manifest, config, appHostDirectory, ct);
    }

    // ── Explain, graph, diff ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        return
        [
            .. app.Deployables.Select(r =>
            {
                var info = new Dictionary<string, string>
                {
                    ["environment"] = cfg.EffectiveEnvironment,
                    ["kind"] = r.Description
                };
                if (r.Region is not null)
                {
                    info["region"] = r.Region;
                }

                if (r.VolumeName is not null && app.Find($"volume.{r.VolumeName}") is { } volume)
                {
                    info["volume"] = volume.Description;
                }

                if ((string?)r.Node["deploy"]?["healthcheckPath"] is { } path)
                {
                    info["healthCheck"] = path;
                }

                if (r.CustomDomains.Count > 0)
                {
                    info["customDomains"] = string.Join(", ", r.CustomDomains);
                }

                if (r.Node["networking"]?["tcpProxies"] is JsonObject proxies && proxies.Count > 0)
                {
                    info["tcpProxies"] = string.Join(", ", proxies.Select(p => p.Key));
                }

                var (image, tag) = r.Image is null ? (null, null) : SplitForDisplay(r.Image);
                return new ServiceExplanation
                {
                    Name = r.Name,
                    Image = image,
                    ImageTag = tag,
                    Count = r.Replicas,
                    Env = r.DisplayEnv,
                    Ports = r.Ports,
                    Dependencies = r.Dependencies,
                    AdditionalInfo = info
                };
            })
        ];
    }

    /// <summary>Edges from what a service uses to the service: <c>From</c> deploys before <c>To</c>.</summary>
    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var app = await GenerateAppAsync(manifest, config, RailwayTargetConfig.From(config), ct);
        var known = app.Deployables.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. app.Deployables.SelectMany(r => r.Dependencies
                .Where(known.Contains)
                .Select(d => new ServiceDependency { From = d, To = r.Name }))
        ];
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        var plan = await PlanChangesAsync(app, cfg, ct);
        ThrowOnErrors(plan.Errors);
        return plan.Entries;
    }

    // ── Planning ──────────────────────────────────────────────────────────────

    /// <summary>Where the config points: the project and the environment (null when it doesn't exist yet and may be created).</summary>
    internal sealed record RailwayTargetScope(string ProjectId, string? EnvironmentId, string EnvironmentName, bool IsEphemeral);

    /// <summary>Everything one plan learned: the live environment, the change set as Railway previewed it, and the diff.</summary>
    private sealed record PlannedChanges(
        IRailwayApi Api,
        RailwayTargetScope Scope,
        LiveEnvironment Live,
        LocalChangeSet Local,
        JsonArray Previewed,
        List<DiffEntry> Entries,
        IReadOnlyList<string> Errors,
        JsonObject? StagedPatch,
        IReadOnlyDictionary<string, IReadOnlyList<string>> MissingCustomDomains,
        bool PendingBuckets);

    private async Task<PlannedChanges> PlanChangesAsync(GeneratedRailwayApp app, RailwayTargetConfig cfg, CancellationToken ct)
    {
        var (api, scope) = await ResolveAsync(cfg, ct);
        var services = await api.ListServicesAsync(scope.ProjectId, ct);
        if (scope.EnvironmentId is null)
        {
            // The environment doesn't exist yet and apply creates it: everything is new.
            var empty = new RailwayEnvironmentSnapshot("", scope.EnvironmentName, scope.ProjectId, [], "", new Dictionary<string, string>());
            var fresh = new LiveEnvironment(empty, services);
            var local0 = ChangeSetBuilder.Build(app, fresh, cfg);
            var custom0 = app.Resources.Where(r => r.CustomDomains.Count > 0).ToDictionary(r => r.Name, r => r.CustomDomains, StringComparer.Ordinal);
            logger.LogInformation(
                "Railway environment '{Environment}' doesn't exist yet; apply creates it. Railway checks the change set once it does.",
                scope.EnvironmentName);
            return new PlannedChanges(api, scope, fresh, local0, (JsonArray)local0.Changes.DeepClone(),
                ChangeSetBuilder.Entries(app, local0.Changes, local0, new Dictionary<string, string>(), custom0),
                [], null, custom0, app.Resources.Any(r => r.Buckets.Count > 0));
        }

        var environmentId = scope.EnvironmentId;
        var snapshot = await api.GetEnvironmentAsync(environmentId, ct);
        if (snapshot.Partials is null)
        {
            throw new InvalidOperationException(
                "Railway didn't report which IaC partial owns each resource (environment.iacPartials). Deployify needs that to " +
                "know what it may change, so it can't deploy to this environment.");
        }

        var needsVolumes = app.Resources.Any(r => r.Type == "volume") || (snapshot.Config["volumes"] as JsonObject)?.Count > 0;
        var needsBuckets = app.Resources.Any(r => r.Type == "bucket");
        var live = new LiveEnvironment(snapshot, services,
            needsVolumes ? await api.ListVolumesAsync(scope.ProjectId, ct) : [],
            needsBuckets ? await api.ListBucketsAsync(scope.ProjectId, ct) : []);

        var pendingBuckets = await AddBucketCredentialsAsync(api, scope, live, app, ct);
        var local = ChangeSetBuilder.Build(app, live, cfg);

        var unknown = new Dictionary<string, string>(StringComparer.Ordinal);
        var staged = await api.GetStagedPatchAsync(environmentId, ct);
        if (staged is not null)
        {
            var stagedIds = (staged["services"] as JsonObject)?.Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var resource in app.Deployables)
            {
                if (live.Service(resource.Name) is { } service && (stagedIds is null || stagedIds.Contains(service.Id)))
                {
                    unknown[resource.Name] = "it has changes staged in Railway's dashboard that aren't deployed yet";
                }
            }
        }

        foreach (var deployment in await api.ListLatestDeploymentsAsync(environmentId, ct))
        {
            if (deployment.InProgress && app.Deployables.Any(r => r.Name == deployment.ServiceName))
            {
                unknown.TryAdd(deployment.ServiceName, $"a deployment is in progress ({deployment.Status})");
            }
        }

        var missingCustom = await MissingCustomDomainsAsync(api, scope, live, app, ct);

        var previewed = new JsonArray();
        var errors = new List<string>();
        if (local.Changes.Count > 0)
        {
            var preview = await api.PreviewChangeSetAsync(environmentId, local.ChangeSet, ct);
            previewed = preview["changeSet"]?["changes"] as JsonArray is { } changes ? (JsonArray)changes.DeepClone() : (JsonArray)local.Changes.DeepClone();
            foreach (var diagnostic in Diagnostics(preview["diagnostics"]))
            {
                if (diagnostic.Severity == "error")
                {
                    errors.Add(diagnostic.Path is { Length: > 0 } path ? $"{path}: {diagnostic.Message}" : diagnostic.Message);
                }
                else
                {
                    logger.LogWarning("Railway: {Message}", diagnostic.Message);
                }
            }
        }

        var entries = ChangeSetBuilder.Entries(app, previewed, local, unknown, missingCustom);
        return new PlannedChanges(api, scope, live, local, previewed, entries, errors, staged, missingCustom, pendingBuckets);
    }

    /// <summary>
    /// Gives the services that use a bucket its credentials as secret variables. Returns true when
    /// a bucket doesn't exist yet, so its credentials come only after an apply creates it.
    /// </summary>
    private static async Task<bool> AddBucketCredentialsAsync(
        IRailwayApi api, RailwayTargetScope scope, LiveEnvironment live, GeneratedRailwayApp app, CancellationToken ct)
    {
        var pending = false;
        foreach (var bucket in app.Resources.Where(r => r.Type == "bucket"))
        {
            var id = live.BucketId(bucket.Name);
            var credentials = id is null ? null : await api.GetBucketCredentialsAsync(scope.ProjectId, live.Snapshot.Id, id, ct);
            if (credentials is null)
            {
                pending = true;
                continue;
            }

            foreach (var service in app.Resources.Where(r => r.Buckets.Any(b => b.Bucket == bucket.Name)))
            {
                var prefix = service.Buckets.First(b => b.Bucket == bucket.Name).Prefix;
                service.SetSecret($"{prefix}ENDPOINT_URL", credentials.Endpoint);
                service.SetSecret($"{prefix}ACCESS_KEY_ID", credentials.AccessKeyId);
                service.SetSecret($"{prefix}SECRET_ACCESS_KEY", credentials.SecretAccessKey);
                service.SetSecret($"{prefix}REGION", credentials.Region);
                service.SetSecret($"{prefix}BUCKET", credentials.BucketName);
            }
        }

        return pending;
    }

    /// <summary>The custom domains each service should have and doesn't, by service.</summary>
    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> MissingCustomDomainsAsync(
        IRailwayApi api, RailwayTargetScope scope, LiveEnvironment live, GeneratedRailwayApp app, CancellationToken ct)
    {
        var missing = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var resource in app.Resources.Where(r => r.CustomDomains.Count > 0))
        {
            var existing = live.Service(resource.Name) is { } service
                ? (await api.ListCustomDomainsAsync(scope.ProjectId, live.Snapshot.Id, service.Id, ct))
                    .Select(d => d.Domain.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal)
                : [];
            var wanted = resource.CustomDomains.Where(d => !existing.Contains(d)).ToList();
            if (wanted.Count > 0)
            {
                missing[resource.Name] = wanted;
            }
        }

        return missing;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RailwayTargetScope> _scopes = new(StringComparer.Ordinal);

    private static string ScopeKey(RailwayTargetConfig cfg) => $"{cfg.ProjectId}|{cfg.EffectiveEnvironment}|{cfg.DeployifyEnvironment}";

    private void ForgetScope(RailwayTargetConfig cfg) => _scopes.TryRemove(ScopeKey(cfg), out _);

    /// <summary>The API client, project and environment the config points at.</summary>
    private async Task<(IRailwayApi Api, RailwayTargetScope Scope)> ResolveAsync(RailwayTargetConfig cfg, CancellationToken ct)
    {
        var token = cfg.ReadToken(GetVariable) ?? throw new InvalidOperationException(MissingToken(cfg));
        var api = Client(token);
        if (_scopes.TryGetValue(ScopeKey(cfg), out var cached) && cached.EnvironmentId is not null)
        {
            return (api, cached);
        }

        RailwayTargetScope scope;
        if (token.IsProjectToken)
        {
            var tokenScope = await api.GetProjectTokenScopeAsync(ct);
            if (cfg.ProjectId is { Length: > 0 } project && project != tokenScope.ProjectId)
            {
                throw new InvalidOperationException(
                    $"RAILWAY_TOKEN is a token for project {tokenScope.ProjectId}, but TargetConfig.railway.ProjectId is {project}.");
            }

            var environments = await api.ListEnvironmentsAsync(tokenScope.ProjectId, ct);
            var tokenEnvironment = environments.FirstOrDefault(e => e.Id == tokenScope.EnvironmentId);
            var tokenName = tokenEnvironment?.Name ?? tokenScope.EnvironmentId;
            if (tokenScope.EnvironmentId != cfg.EffectiveEnvironment && !Matches(tokenEnvironment, cfg.EffectiveEnvironment))
            {
                // Also without an explicit Environment: a PR environment would otherwise deploy over the token's
                // environment, and destroying it would delete what runs there.
                throw new InvalidOperationException(
                    $"RAILWAY_TOKEN is a token for environment '{tokenName}', but this deploys to Railway environment " +
                    $"'{cfg.EffectiveEnvironment}'. " +
                    (cfg.CreateEnvironment
                        ? $"A project token can't create environments: set {cfg.TokenVariable} to an account or workspace token instead."
                        : string.IsNullOrWhiteSpace(cfg.Environment)
                            ? $"Use a token for that environment, or set TargetConfig.railway.Environment to '{tokenName}' to deploy there."
                            : "Use a token for that environment."));
            }

            scope = new RailwayTargetScope(tokenScope.ProjectId, tokenScope.EnvironmentId, tokenName, tokenEnvironment?.IsEphemeral ?? false);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(cfg.ProjectId))
            {
                throw new InvalidOperationException(
                    "Set TargetConfig.railway.ProjectId to the Railway project to deploy into (Project Settings → General in Railway), " +
                    "or use a project token in RAILWAY_TOKEN instead.");
            }

            var all = await api.ListEnvironmentsAsync(cfg.ProjectId, ct);
            var environment = all.FirstOrDefault(e => Matches(e, cfg.EffectiveEnvironment));
            if (environment is null && !cfg.CreateEnvironment)
            {
                throw new InvalidOperationException(
                    $"Railway project {cfg.ProjectId} has no environment '{cfg.EffectiveEnvironment}'" +
                    (all.Count > 0 ? $" (it has {string.Join(", ", all.Select(e => e.Name))})" : "") +
                    ". Create it in Railway, set TargetConfig.railway.Environment, or set CreateEnvironment to let Deployify create it.");
            }

            scope = new RailwayTargetScope(cfg.ProjectId, environment?.Id, environment?.Name ?? cfg.EffectiveEnvironment,
                environment?.IsEphemeral ?? false);
        }

        _scopes[ScopeKey(cfg)] = scope;
        return (api, scope);
    }

    private static bool Matches(RailwayEnvironmentRef? environment, string nameOrId)
        => environment is not null &&
           (environment.Id == nameOrId || string.Equals(environment.Name, nameOrId, StringComparison.OrdinalIgnoreCase));

    private void Report(PlannedChanges plan)
    {
        foreach (var note in plan.Local.Notes)
        {
            logger.LogWarning("{Note}", note);
        }

        if (plan.StagedPatch is not null)
        {
            logger.LogWarning(
                "Railway environment '{Environment}' has staged changes that aren't deployed yet; apply refuses to run until they're deployed or discarded.",
                plan.Live.Snapshot.Name);
        }

        foreach (var name in plan.Local.MissingDomains)
        {
            logger.LogInformation("Apply will generate a public Railway domain for {Service}.", name);
        }

        foreach (var (name, domains) in plan.MissingCustomDomains)
        {
            logger.LogInformation("Apply will add custom domain(s) {Domains} to {Service}.", string.Join(", ", domains), name);
        }

        if (plan.PendingBuckets)
        {
            logger.LogInformation("Apply creates the bucket(s) first, then gives the services that use them their credentials.");
        }
    }

    private static void ThrowOnErrors(IReadOnlyList<string> errors)
    {
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Railway rejects the change set:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  - " + e)));
        }
    }

    private static IEnumerable<(string Severity, string? Path, string Message)> Diagnostics(JsonNode? node)
        => (node as JsonArray ?? []).OfType<JsonObject>().Select(d => (
            d["severity"]?.GetValue<string>() ?? "error",
            d["path"]?.GetValue<string>(),
            d["message"]?.GetValue<string>() ?? d.ToJsonString()));

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<GeneratedRailwayApp> GenerateAppAsync(
        AspireManifest manifest, EnvironmentConfig config, RailwayTargetConfig cfg, CancellationToken ct)
    {
        var app = await _generator.GenerateAsync(manifest, config, cfg, GetVariable, ct);
        foreach (var warning in app.Warnings)
        {
            logger.LogWarning("{Warning}", warning);
        }

        return app;
    }

    /// <summary>Generates the app and refuses to go on when it can't be deployed as is.</summary>
    private async Task<GeneratedRailwayApp> GenerateCheckedAsync(
        AspireManifest manifest, EnvironmentConfig config, RailwayTargetConfig cfg, CancellationToken ct)
    {
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        if (app.Problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The app can't be deployed to Railway as configured:" + Environment.NewLine +
                string.Join(Environment.NewLine, app.Problems.Select(p => "  - " + p)));
        }

        return app;
    }

    /// <summary>One client per token for the life of the plugin, so connections are reused.</summary>
    private IRailwayApi Client(RailwayToken token) => _clients.GetOrAdd(token, ApiFactory);

    private static string MissingToken(RailwayTargetConfig cfg)
        => $"Set {cfg.TokenVariable} to a Railway account or workspace token, or RAILWAY_TOKEN to a project token " +
           "(create one at https://railway.com/account/tokens, or under Project Settings → Tokens).";

    /// <summary>One plan line per service: several changed fields of one resource are one update.</summary>
    private static IEnumerable<DiffEntry> Collapse(IEnumerable<DiffEntry> entries)
        => entries.GroupBy(e => e.ServiceName).Select(g => g.First());

    private static (string Image, string? Tag) SplitForDisplay(string image)
    {
        var at = image.IndexOf('@');
        if (at >= 0)
        {
            return (image[..at], image[(at + 1)..]);
        }

        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? (image[..colon], image[(colon + 1)..]) : (image, null);
    }
}
