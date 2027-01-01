using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Fly;

/// <summary>
/// Deploys an Aspire app to Fly.io: projects and containers become Fly apps running Machines,
/// public on <c>{app}.fly.dev</c> or private on the organization's network at
/// <c>{app}.flycast</c>; Postgres containers become Fly Managed Postgres clusters.
///
/// Output: <c>{outputDir}/{prefix}.fly.json</c>, what will be deployed with secrets masked, and a
/// <c>fly.toml</c> per app under <c>{outputDir}/fly/</c>.
///
/// Plan reads each app's Machines, secrets, addresses and certificates and compares them. Apply
/// creates the databases first, then each app (with its addresses, certificates, secrets and
/// volumes), runs its release command, and replaces its Machines with <see cref="FlyUpdateStrategy"/>,
/// waiting for each to become healthy. Everything goes through the Machines API; flyctl isn't needed.
/// </summary>
public sealed partial class FlyDeploymentTarget(IPublisher publisher, ILogger<FlyDeploymentTarget> logger)
    : IDeploymentTarget, IResourceLifecycle, IServiceLogSource
{
    public const string Id = "fly";

    private readonly FlyGenerator _generator = new();

    private readonly ConcurrentDictionary<string, IFlyApi> _clients = new(StringComparer.Ordinal);

    public DeploymentTargetType TargetType { get; } = DeploymentTargetType.Parse(Id);

    public string DisplayName => "Fly.io";

    /// <summary>Creates the API client for a token; tests swap in a fake.</summary>
    internal Func<string, IFlyApi> ApiFactory { get; init; } = token => new FlyApi(token);

    /// <summary>Reads environment variables (the token); replaceable in tests.</summary>
    internal Func<string, string?> GetVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Runs crane, skopeo or docker to copy images into Fly's registry; replaceable in tests.</summary>
    internal IProcessRunner Processes { get; init; } = ProcessRunner.Default;

    /// <summary>How often apply checks on a Machine or a new database.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        if (cfg.ReadToken(GetVariable) is not { } token)
        {
            return (false, MissingToken(cfg));
        }

        return await Client(token).PingAsync(cfg.Org, ct) is { } error ? (false, error) : (true, null);
    }

    // ── Generate and validate ────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var fly = await GenerateFlyAsync(manifest, config, null, ct);
        foreach (var problem in fly.Problems)
        {
            logger.LogWarning("{Problem}", problem);
        }

        return await FlyGenerator.WriteAsync(fly, outputDirectory, ct);
    }

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var fly = await GenerateFlyAsync(manifest, config, null, ct);
        var paths = await FlyGenerator.WriteAsync(fly, outputDirectory, ct);
        var errors = new List<string>(fly.Problems);
        errors.AddRange(fly.Unresolved.Select(u => $"unresolved placeholder {u}"));
        return [new ValidationResult { ArtifactName = paths[0], Errors = errors }];
    }

    // ── Plan and diff ────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (fly, entries) = await CompareAsync(manifest, config, ct);
        await FlyGenerator.WriteAsync(fly, outputDirectory, ct);
        return PlanResult.FromDiff(Collapse(entries));
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => (await CompareAsync(manifest, config, ct)).Entries;

    private async Task<(GeneratedFly Fly, List<DiffEntry> Entries)> CompareAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct)
    {
        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);

        // Generate once to learn the names, then again with the databases that exist, so
        // connection strings compare as apply will set them.
        var first = await GenerateCheckedAsync(manifest, config, null, ct);
        var live = await LoadLiveAsync(api, cfg, first, ct);
        var known = new FlyKnownState { Connections = await LoadConnectionsAsync(api, first, live, ct) };
        var fly = await GenerateCheckedAsync(manifest, config, known, ct, quiet: true);
        await CheckOwnershipAsync(api, cfg, fly, live, ct);

        foreach (var app in fly.Apps.Where(a => live.Apps.TryGetValue(a.Name, out var l) && !l.Secrets.ValuesKnown && a.Secrets.Count > 0))
        {
            logger.LogWarning("{Resource}: the API token can't read '{App}''s secrets back, so plan can't tell whether they changed; " +
                              "apply sets them again and restarts its Machines.", app.Resource, app.Name);
        }

        foreach (var db in fly.Databases)
        {
            if (!live.Databases.TryGetValue(db.Name, out var existing))
            {
                logger.LogInformation("Apply will create {Description} '{Name}' for {Resource}.", db.Description, db.Name, db.Resource);
            }
            else if (existing.Plan is { } plan && plan != db.Plan)
            {
                logger.LogWarning("{Resource}: '{Name}' runs plan {Live}, not {Plan}. Deployify doesn't change a cluster's plan; " +
                                  "change it in the Fly dashboard.", db.Resource, db.Name, plan, db.Plan);
            }
        }

        return (fly, FlyDiff.Compare(fly, live));
    }

    // ── Apply ────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var token = cfg.ReadToken(GetVariable) ?? throw new InvalidOperationException(MissingToken(cfg));
        var api = Client(token);

        var fly = await GenerateCheckedAsync(manifest, config, null, ct);
        await FlyGenerator.WriteAsync(fly, outputDirectory, ct);

        var live = await LoadLiveAsync(api, cfg, fly, ct);
        await CheckOwnershipAsync(api, cfg, fly, live, ct);

        var connections = await EnsureDatabasesAsync(api, cfg, fly, live, ct);
        fly = await GenerateCheckedAsync(manifest, config, new FlyKnownState { Connections = connections }, ct, quiet: true);

        var images = new FlyImages(Processes, token, logger);
        var results = new List<DeploymentResult>();
        foreach (var resource in DependencyOrder(fly.Apps))
        {
            var app = fly.Apps.First(a => a.Resource == resource);
            try
            {
                results.Add(await ApplyAppAsync(api, cfg, app, live.Apps.GetValueOrDefault(app.Name), images, ct));
            }
            catch (Exception ex) when (ex is FlyApiException or InvalidOperationException or TimeoutException)
            {
                logger.LogError("{Resource}: {Error}", resource, ex.Message);
                results.Add(new DeploymentResult { ServiceName = resource, Success = false, Error = ex.Message });
            }
        }

        await AttachDatabasesAsync(api, fly, live, ct);

        results.AddRange(fly.Databases.Select(d => new DeploymentResult
        {
            ServiceName = d.Resource, DeploymentId = live.Databases.GetValueOrDefault(d.Name)?.Id, Success = true
        }));
        return results;
    }

    /// <summary>Brings one app in line: the app itself, its addresses, certificates, image, secrets, volumes and Machines.</summary>
    private async Task<DeploymentResult> ApplyAppAsync(
        IFlyApi api, FlyTargetConfig cfg, DesiredApp app, FlyLiveApp? current, FlyImages images, CancellationToken ct)
    {
        if (current is null)
        {
            var created = await api.CreateAppAsync(app.Name, cfg.Org, ct);
            await api.UpdateSecretsAsync(app.Name, new Dictionary<string, string?> { [FlyDiff.OwnerSecret] = cfg.Owner }, ct);
            logger.LogInformation("Created Fly app '{Name}' in {Org}.", app.Name, cfg.Org);
            current = new FlyLiveApp
            {
                App = created,
                Owner = cfg.Owner,
                HasMarker = true,
                Secrets = new FlySecrets(new Dictionary<string, string?> { [FlyDiff.OwnerSecret] = cfg.Owner }, true)
            };
        }

        foreach (var type in FlyDiff.MissingIps(app, current.Ips))
        {
            await api.AssignIpAsync(app.Name, type, cfg.Org, ct);
            logger.LogInformation("Gave '{Name}' a {Type} address{Note}.", app.Name, type,
                type == "private_v6" ? $" ({app.Name}.flycast)" : "");
        }

        foreach (var domain in app.CustomDomains.Where(d =>
                     !current.Certificates.Any(c => string.Equals(c.Hostname, d, StringComparison.OrdinalIgnoreCase))))
        {
            await api.AddCertificateAsync(app.Name, domain, ct);
            logger.LogInformation("Added custom domain {Domain} to '{Name}'; Fly issues its certificate once its DNS record " +
                                  "points at the app (fly certs check {Domain} --app {Name}).", domain, app.Name, domain, app.Name);
        }

        if (app.Copy is { } copy)
        {
            await images.CopyAsync(copy, ct);
        }

        ulong? secretsVersion = null;
        var updates = FlyDiff.SecretUpdates(app, current.Secrets, cfg.Owner);
        if (updates.Count > 0)
        {
            var version = await api.UpdateSecretsAsync(app.Name, updates, ct);
            if (updates.Keys.Any(k => k != FlyDiff.OwnerSecret))
            {
                secretsVersion = version;
                logger.LogInformation("Set {Count} secret(s) of '{Name}'.", updates.Count(u => u.Key != FlyDiff.OwnerSecret), app.Name);
            }
        }

        var volumes = app.Volume is null ? [] : await EnsureVolumeSizesAsync(api, app, ct);

        var machines = current.Machines;
        var changing = secretsVersion is not null ||
                       machines.Count != app.Instances ||
                       machines.Any(m => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != app.ConfigHash) ||
                       !SameRegions(machines, app);
        if (!changing)
        {
            logger.LogInformation("'{Name}' is up to date.", app.Name);
            return new DeploymentResult { ServiceName = app.Resource, DeploymentId = app.Name, Success = true };
        }

        var deadline = DateTimeOffset.UtcNow.AddMinutes(cfg.DeployTimeoutMinutes);
        if (app.ReleaseCommand is not null)
        {
            var releaseError = await RunReleaseCommandAsync(api, app, secretsVersion, deadline, ct);
            if (releaseError is not null)
            {
                return new DeploymentResult { ServiceName = app.Resource, DeploymentId = app.Name, Success = false, Error = releaseError };
            }
        }

        var error = await UpdateMachinesAsync(api, cfg, app, machines, volumes, secretsVersion, deadline, ct);
        if (error is null && app.Exposure == FlyExposure.Public)
        {
            logger.LogInformation("'{Name}' is live at https://{Name}.fly.dev.", app.Name, app.Name);
        }

        return new DeploymentResult { ServiceName = app.Resource, DeploymentId = app.Name, Success = error is null, Error = error };
    }

    /// <summary>Grows the app's volumes that are smaller than asked for, and returns all of them.</summary>
    private async Task<List<FlyVolume>> EnsureVolumeSizesAsync(IFlyApi api, DesiredApp app, CancellationToken ct)
    {
        var volumes = (await api.ListVolumesAsync(app.Name, ct)).ToList();
        foreach (var volume in volumes.Where(v => v.Name == app.Volume!.Name && v.SizeGB < app.Volume.SizeGB))
        {
            await api.ExtendVolumeAsync(app.Name, volume.Id, app.Volume!.SizeGB, ct);
            logger.LogInformation("Grew volume {Id} of '{Name}' to {Size} GB.", volume.Id, app.Name, app.Volume.SizeGB);
        }

        foreach (var volume in volumes.Where(v => v.Name == app.Volume!.Name && v.SizeGB > app.Volume.SizeGB))
        {
            logger.LogWarning("'{Name}': volume {Id} is {Size} GB, more than the {Want} GB asked for; Fly volumes can't shrink.",
                app.Name, volume.Id, volume.SizeGB, app.Volume!.SizeGB);
        }

        return volumes;
    }

    // ── Databases ────────────────────────────────────────────────────────────

    /// <summary>Creates the clusters that are missing and their databases, waits until all are ready, and returns how to reach each.</summary>
    private async Task<Dictionary<string, FlyDbConnection>> EnsureDatabasesAsync(
        IFlyApi api, FlyTargetConfig cfg, GeneratedFly fly, FlyLive live, CancellationToken ct)
    {
        var connections = new Dictionary<string, FlyDbConnection>(StringComparer.Ordinal);
        foreach (var db in fly.Databases)
        {
            if (!live.Databases.TryGetValue(db.Name, out var cluster))
            {
                cluster = await api.CreatePostgresAsync(db.CreateBody(cfg.Org), ct);
                logger.LogInformation("Creating {Description} '{Name}' for {Resource}; this usually takes a few minutes.",
                    db.Description, db.Name, db.Resource);
            }

            var deadline = DateTimeOffset.UtcNow.AddMinutes(cfg.DatabaseTimeoutMinutes);
            while (!cluster.IsReady)
            {
                if (cluster.HasFailed)
                {
                    throw new InvalidOperationException($"Managed Postgres '{db.Name}' is {cluster.Status}. Check it in the Fly dashboard.");
                }

                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException(
                        $"'{db.Name}' was still {cluster.Status} after {cfg.DatabaseTimeoutMinutes} minutes. Run apply again once it is ready.");
                }

                await Task.Delay(PollInterval, ct);
                cluster = await api.GetPostgresAsync(cluster.Id, ct)
                          ?? throw new InvalidOperationException($"'{db.Name}' disappeared while Deployify waited for it.");
            }

            if (cluster.DirectHost is null)
            {
                cluster = await api.GetPostgresAsync(cluster.Id, ct) ?? cluster;
            }

            live.Databases[db.Name] = cluster;
            var existing = await api.ListPostgresDatabasesAsync(cluster.Id, ct);
            foreach (var name in db.DatabaseNames.Where(n => !existing.Contains(n, StringComparer.Ordinal)))
            {
                await api.CreatePostgresDatabaseAsync(cluster.Id, name, ct);
                logger.LogInformation("Created database '{Database}' in '{Name}'.", name, db.Name);
            }

            connections[db.Resource] = await ConnectionAsync(api, db, cluster, ct);
        }

        return connections;
    }

    private static async Task<FlyDbConnection> ConnectionAsync(IFlyApi api, FlyDatabase db, FlyPostgres cluster, CancellationToken ct)
    {
        var (host, port) = db.Endpoint(cluster);
        if (host is null)
        {
            throw new InvalidOperationException($"Fly returned no address for Managed Postgres '{db.Name}'.");
        }

        var credentials = await api.GetPostgresCredentialsAsync(cluster.Id, FlyDatabase.DefaultUser, ct);
        return new FlyDbConnection(host, port, credentials.Username, credentials.Password);
    }

    /// <summary>How to reach the clusters that exist and are ready, by resource.</summary>
    private static async Task<Dictionary<string, FlyDbConnection>> LoadConnectionsAsync(
        IFlyApi api, GeneratedFly fly, FlyLive live, CancellationToken ct)
    {
        var connections = new Dictionary<string, FlyDbConnection>(StringComparer.Ordinal);
        foreach (var db in fly.Databases)
        {
            if (live.Databases.TryGetValue(db.Name, out var cluster) && cluster.IsReady && db.Endpoint(cluster).Host is not null)
            {
                connections[db.Resource] = await ConnectionAsync(api, db, cluster, ct);
            }
        }

        return connections;
    }

    /// <summary>Records which apps use which cluster, as <c>fly mpg attach</c> does, so the Fly dashboard shows it. Best effort.</summary>
    private async Task AttachDatabasesAsync(IFlyApi api, GeneratedFly fly, FlyLive live, CancellationToken ct)
    {
        foreach (var db in fly.Databases)
        {
            if (!live.Databases.TryGetValue(db.Name, out var cluster))
            {
                continue;
            }

            var users = fly.Apps.Where(a => a.Dependencies.Contains(db.Resource) || a.Dependencies.Any(db.Children.ContainsKey));
            foreach (var app in users)
            {
                try
                {
                    await api.AttachPostgresAsync(cluster.Id, app.Name, ct);
                }
                catch (FlyApiException ex)
                {
                    logger.LogDebug("Couldn't record that '{App}' uses '{Db}': {Error}", app.Name, db.Name, ex.Message);
                }
            }
        }
    }

    // ── Publish ──────────────────────────────────────────────────────────────

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
    {
        if (manifest.Resources.Values.Any(r => r.IsDeployable && r.IsBuiltImage))
        {
            if (string.IsNullOrWhiteSpace(config.ContainerRegistry))
            {
                throw new InvalidOperationException(
                    "Set ContainerRegistry (for example ghcr.io/<owner>) to the registry Deployify pushes its images to. " +
                    "apply then copies them into registry.fly.io, where Fly pulls them from.");
            }

            if (FlyNames.IsFlyRegistry(config.ContainerRegistry))
            {
                throw new InvalidOperationException(
                    $"ContainerRegistry can't be {FlyNames.Registry}, which holds one repository per app. Push to another registry " +
                    "(for example ghcr.io/<owner>); apply copies each image into registry.fly.io.");
            }
        }

        return publisher.PublishAsync(manifest, config, appHostDirectory, ct);
    }

    // ── Explain and graph ────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var fly = await GenerateFlyAsync(manifest, config, null, ct);
        var apps = fly.Apps.Select(a =>
        {
            var (image, tag, digest) = FlyNames.SplitImage(a.Image);
            var info = new Dictionary<string, string>
            {
                ["fly"] = $"app '{a.Name}' in {fly.Org} ({a.Exposure.ToString().ToLowerInvariant()})",
                ["vm"] = $"{a.CpuKind}-cpu-{a.Cpus}x, {a.MemoryMb} MB",
                ["regions"] = string.Join(", ", a.Regions)
            };
            if (a.Exposure == FlyExposure.Public)
            {
                info["url"] = $"https://{a.Name}.fly.dev";
            }

            if (a.Exposure != FlyExposure.None)
            {
                info["private"] = $"{a.Name}.flycast";
            }

            if (a.HealthCheck is { } check)
            {
                info["healthCheck"] = $"{check.Path} on {check.Port}";
            }

            if (a.Volume is { } volume)
            {
                info["volume"] = $"{volume.SizeGB} GB at {volume.MountPath}, one per Machine";
            }

            return new ServiceExplanation
            {
                Name = a.Resource,
                Image = image,
                ImageTag = tag ?? digest,
                Count = a.Instances,
                Env = new Dictionary<string, string>(a.DisplayEnv),
                Ports = [.. a.Ports.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))],
                Dependencies = [.. a.Dependencies],
                AdditionalInfo = info
            };
        });
        var databases = fly.Databases.Select(d => new ServiceExplanation
        {
            Name = d.Resource,
            AdditionalInfo = new Dictionary<string, string> { ["fly"] = $"{d.Description} '{d.Name}'" }
        });
        return [.. apps, .. databases];
    }

    /// <summary>Edges from what an app uses to the app: <c>From</c> deploys before <c>To</c>.</summary>
    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var fly = await GenerateFlyAsync(manifest, config, null, ct);
        var known = fly.Apps.Select(a => a.Resource).Concat(fly.Databases.Select(d => d.Resource)).ToHashSet(StringComparer.Ordinal);
        var children = fly.Databases.SelectMany(d => d.Children.Keys.Select(c => (Child: c, Server: d.Resource)))
            .ToDictionary(x => x.Child, x => x.Server, StringComparer.Ordinal);
        return
        [
            .. fly.Apps.SelectMany(a => a.Dependencies
                .Select(d => children.GetValueOrDefault(d) ?? d)
                .Where(known.Contains)
                .Distinct()
                .Select(d => new ServiceDependency { From = d, To = a.Resource }))
        ];
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<GeneratedFly> GenerateFlyAsync(
        AspireManifest manifest, EnvironmentConfig config, FlyKnownState? known, CancellationToken ct, bool quiet = false)
    {
        var fly = await _generator.GenerateAsync(manifest, config, FlyTargetConfig.From(config), known, ct);
        if (!quiet)
        {
            foreach (var warning in fly.Warnings)
            {
                logger.LogWarning("{Warning}", warning);
            }
        }

        return fly;
    }

    /// <summary>Generates and refuses to go on when the app can't be deployed as configured.</summary>
    private async Task<GeneratedFly> GenerateCheckedAsync(
        AspireManifest manifest, EnvironmentConfig config, FlyKnownState? known, CancellationToken ct, bool quiet = false)
    {
        var fly = await GenerateFlyAsync(manifest, config, known, ct, quiet);
        if (fly.Problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The app can't be deployed to Fly as configured:" + Environment.NewLine +
                string.Join(Environment.NewLine, fly.Problems.Select(p => "  - " + p)));
        }

        return fly;
    }

    /// <summary>
    /// What exists: the apps Deployify deploys (with their Machines, secrets, addresses,
    /// certificates and volumes), the apps of this environment the AppHost no longer has, and the
    /// Managed Postgres clusters by name.
    /// </summary>
    private static async Task<FlyLive> LoadLiveAsync(IFlyApi api, FlyTargetConfig cfg, GeneratedFly fly, CancellationToken ct)
    {
        var live = new FlyLive();
        var wanted = fly.Apps.ToDictionary(a => a.Name, StringComparer.Ordinal);
        foreach (var app in await api.ListAppsAsync(cfg.Org, ct))
        {
            if (wanted.TryGetValue(app.Name, out var desired))
            {
                live.Apps[app.Name] = await LoadAppAsync(api, app, desired, ct);
            }
            else if (app.Name.StartsWith(fly.Prefix, StringComparison.Ordinal))
            {
                var secrets = await api.ListSecretsAsync(app.Name, ct);
                if (IsOwnedBy(secrets, cfg.Owner))
                {
                    live.Orphans[app.Name] = new FlyLiveApp { App = app, Secrets = secrets, HasMarker = true, Owner = cfg.Owner };
                }
            }
        }

        if (fly.Databases.Count > 0)
        {
            var names = fly.Databases.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var summary in (await api.ListPostgresAsync(cfg.Org, ct)).Where(p => names.Contains(p.Name)))
            {
                live.Databases[summary.Name] = await api.GetPostgresAsync(summary.Id, ct) ?? summary;
            }
        }

        return live;
    }

    private static async Task<FlyLiveApp> LoadAppAsync(IFlyApi api, FlyApp app, DesiredApp desired, CancellationToken ct)
    {
        var secrets = await api.ListSecretsAsync(app.Name, ct);
        secrets.Values.TryGetValue(FlyDiff.OwnerSecret, out var owner);
        return new FlyLiveApp
        {
            App = app,
            Machines = await OwnMachinesAsync(api, app.Name, ct),
            Secrets = secrets,
            Volumes = desired.Volume is null ? [] : await api.ListVolumesAsync(app.Name, ct),
            Ips = desired.Exposure == FlyExposure.None ? [] : await api.ListIpsAsync(app.Name, ct),
            Certificates = desired.CustomDomains.Count == 0 ? [] : await api.ListCertificatesAsync(app.Name, ct),
            HasMarker = secrets.Values.ContainsKey(FlyDiff.OwnerSecret),
            Owner = owner
        };
    }

    /// <summary>The app's Machines, without the temporary ones Deployify starts (release commands, canaries).</summary>
    private static async Task<IReadOnlyList<FlyMachine>> OwnMachinesAsync(IFlyApi api, string app, CancellationToken ct)
        => [.. (await api.ListMachinesAsync(app, ct)).Where(m => !m.Metadata.ContainsKey(DesiredApp.RoleKey))];

    /// <summary>True when the secrets carry this environment's marker (or a marker Deployify can't read).</summary>
    private static bool IsOwnedBy(FlySecrets secrets, string owner)
        => secrets.Values.TryGetValue(FlyDiff.OwnerSecret, out var value) && (value is null || value == owner);

    /// <summary>
    /// Apps of the names Deployify would use that it didn't create for this environment. It won't
    /// touch them unless the resource is in Adopt.
    /// </summary>
    private static async Task CheckOwnershipAsync(IFlyApi api, FlyTargetConfig cfg, GeneratedFly fly, FlyLive live, CancellationToken ct)
    {
        var taken = new List<string>();
        foreach (var app in fly.Apps)
        {
            if (live.Apps.TryGetValue(app.Name, out var current))
            {
                if (current.HasMarker && current.Owner is not null && current.Owner != cfg.Owner)
                {
                    taken.Add($"{app.Resource}: '{app.Name}' belongs to another Deployify environment ({current.Owner}).");
                }
                else if (!current.HasMarker && !cfg.Adopt.Contains(app.Resource))
                {
                    taken.Add($"{app.Resource}: an app named '{app.Name}' already exists in {cfg.Org}, and Deployify didn't create it. " +
                              $"Add {app.Resource} to TargetConfig.fly.Adopt to take it over.");
                }

                continue;
            }

            var (_, elsewhere) = await api.FindAppAsync(app.Name, ct);
            if (elsewhere)
            {
                taken.Add($"{app.Resource}: the app name '{app.Name}' is taken outside {cfg.Org} (Fly app names are global). " +
                          "Set Project or NamePrefix to something more distinctive.");
            }
        }

        if (taken.Count > 0)
        {
            throw new InvalidOperationException(
                "Deployify only changes apps it created for this environment:" + Environment.NewLine +
                string.Join(Environment.NewLine, taken.Select(t => "  - " + t)));
        }
    }

    private static bool SameRegions(IReadOnlyList<FlyMachine> machines, DesiredApp app)
    {
        var have = machines.GroupBy(m => m.Region, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var want = app.MachinesPerRegion;
        return have.Count == want.Count && have.All(kv => want.TryGetValue(kv.Key, out var n) && n == kv.Value);
    }

    /// <summary>The apps, each after the apps it uses (cycles are broken in manifest order).</summary>
    internal static List<string> DependencyOrder(IReadOnlyList<DesiredApp> apps)
    {
        var byResource = apps.ToDictionary(a => a.Resource, StringComparer.Ordinal);
        var order = new List<string>();
        var state = new Dictionary<string, bool>(StringComparer.Ordinal); // false: visiting, true: done
        void Visit(string resource)
        {
            if (state.ContainsKey(resource))
            {
                return;
            }

            state[resource] = false;
            foreach (var dependency in byResource[resource].Dependencies.Where(byResource.ContainsKey))
            {
                Visit(dependency);
            }

            state[resource] = true;
            order.Add(resource);
        }

        foreach (var app in apps)
        {
            Visit(app.Resource);
        }

        return order;
    }

    /// <summary>One plan line per app: several changed fields of one app are one update.</summary>
    private static IEnumerable<DiffEntry> Collapse(IEnumerable<DiffEntry> entries)
        => entries.GroupBy(e => e.ServiceName).Select(g => g.First());

    private IFlyApi Api(FlyTargetConfig cfg)
        => Client(cfg.ReadToken(GetVariable) ?? throw new InvalidOperationException(MissingToken(cfg)));

    /// <summary>One client per token for the life of the plugin, so connections are reused.</summary>
    private IFlyApi Client(string token) => _clients.GetOrAdd(token, ApiFactory);

    private static string MissingToken(FlyTargetConfig cfg)
        => $"Set {cfg.TokenVariable} to a Fly API token for organization '{cfg.Org}' (fly tokens create org -o {cfg.Org}).";
}
