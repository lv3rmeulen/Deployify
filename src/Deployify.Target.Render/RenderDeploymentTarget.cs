using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Render;

/// <summary>
/// Deploys an Aspire app to Render: projects and containers become image-backed web services,
/// private services and background workers in one project environment; Postgres and Redis
/// containers become Render Postgres databases and Render Key Value instances.
///
/// Output: <c>{outputDir}/{prefix}.render.json</c>, what will be deployed with secrets masked.
///
/// Plan reads the environment and compares each service's settings and variables. Apply
/// creates the project environment and databases it needs, then creates or updates the
/// services in dependency order (a new service's private hostname is only known once Render
/// created it) and waits for their deploys to go live.
/// </summary>
public sealed partial class RenderDeploymentTarget(IPublisher publisher, ILogger<RenderDeploymentTarget> logger)
    : IDeploymentTarget, IResourceLifecycle, IServiceLogSource
{
    public const string Id = "render";

    private readonly RenderGenerator _generator = new();

    private readonly ConcurrentDictionary<string, IRenderApi> _clients = new(StringComparer.Ordinal);

    public DeploymentTargetType TargetType { get; } = DeploymentTargetType.Parse(Id);

    public string DisplayName => "Render";

    /// <summary>Creates the API client for a key; tests swap in a fake.</summary>
    internal Func<string, IRenderApi> ApiFactory { get; init; } = token => new RenderApi(token);

    /// <summary>Reads environment variables (the key, registry credentials); replaceable in tests.</summary>
    internal Func<string, string?> GetVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>How often apply checks on a deploy or a new database.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        if (cfg.ReadToken(GetVariable) is not { } token)
        {
            return (false, MissingToken(cfg));
        }

        var api = Client(token);
        if (await api.PingAsync(ct) is { } error)
        {
            return (false, error);
        }

        try
        {
            await ResolveOwnerAsync(api, cfg, ct);
            return (true, null);
        }
        catch (InvalidOperationException ex)
        {
            return (false, ex.Message);
        }
    }

    // ── Generate and validate ────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var render = await GenerateRenderAsync(manifest, config, null, ct);
        foreach (var problem in render.Problems)
        {
            logger.LogWarning("{Problem}", problem);
        }

        return [await RenderGenerator.WriteAsync(render, outputDirectory, ct)];
    }

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var render = await GenerateRenderAsync(manifest, config, null, ct);
        var path = await RenderGenerator.WriteAsync(render, outputDirectory, ct);
        var errors = new List<string>(render.Problems);
        errors.AddRange(render.Unresolved.Select(u => $"unresolved placeholder {u}"));
        return [new ValidationResult { ArtifactName = path, Errors = errors }];
    }

    // ── Plan and diff ────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (render, entries) = await CompareAsync(manifest, config, ct);
        await RenderGenerator.WriteAsync(render, outputDirectory, ct);
        return PlanResult.FromDiff(Collapse(entries));
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => (await CompareAsync(manifest, config, ct)).Entries;

    private async Task<(GeneratedRender Render, List<DiffEntry> Entries)> CompareAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);

        // Generate once to learn the names, then again with what exists, so hostnames and
        // connection strings compare as apply will set them.
        var first = await GenerateCheckedAsync(manifest, config, null, ct);
        var live = await LoadLiveAsync(api, cfg, ownerId, first, ct);
        foreach (var service in first.Services)
        {
            if (live.Services.TryGetValue(service.Name, out var current))
            {
                live.Deploys[current.Id] = await api.ListDeploysAsync(current.Id, RenderServing.DeploysToRead, ct);
            }
        }

        var known = new RenderKnownState
        {
            Hosts = live.Services.Values.ToDictionary(s => ResourceOf(first, s.Name), s => s.Slug, StringComparer.Ordinal),
            Connections = await LoadConnectionsAsync(api, first, live, ct)
        };
        var render = await GenerateCheckedAsync(manifest, config, known, ct, quiet: true);
        await CheckTakenNamesAsync(api, cfg, ownerId, render, live, ct);
        CheckImpossibleChanges(render, live);

        if (live.Environment is null)
        {
            if (!cfg.CreateProject)
            {
                throw new InvalidOperationException(
                    $"Render project '{cfg.Project}' has no environment '{cfg.EffectiveEnvironment}', and CreateProject is false.");
            }

            logger.LogInformation("Apply will create Render environment '{Environment}' in project '{Project}'.",
                cfg.EffectiveEnvironment, cfg.Project);
        }

        foreach (var db in render.Databases)
        {
            if (live.Datastores.TryGetValue(db.Name, out var existing) && existing.Plan is { } plan && plan != db.Plan)
            {
                logger.LogWarning("{Resource}: '{Name}' runs plan {Live}, not {Plan}. Deployify doesn't resize databases; change it in the Render Dashboard.",
                    db.Resource, db.Name, plan, db.Plan);
            }
            else if (existing is null)
            {
                logger.LogInformation("Apply will create {Description} '{Name}' for {Resource}.", db.Description, db.Name, db.Resource);
            }
        }

        return (render, RenderDiff.Compare(render, live));
    }

    // ── Apply ────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (cfg, api, ownerId, environment, live, credential, hosts, known, render) =
            await PrepareApplyAsync(manifest, config, outputDirectory, ct);

        var deploys = new Dictionary<string, (string ServiceId, string? DeployId)>(StringComparer.Ordinal);
        var applied = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var resource in DependencyOrder(render.Services))
        {
            // A service created earlier in this loop now has a hostname: generate again so the
            // services that call it get its real address.
            var service = render.Services.First(s => s.Resource == resource);
            var credentialId = CredentialFor(credential, service);
            if (!live.Services.TryGetValue(service.Name, out var current))
            {
                var (created, deployId) = await api.CreateServiceAsync(
                    service.CreateBody(ownerId, environment.Id, cfg.Region, credentialId), ct);
                logger.LogInformation("Created Render {Type} '{Name}' ({Id}).", service.ApiType, service.Name, created.Id);
                live.Services[service.Name] = created;
                hosts[resource] = created.Slug;
                await AddCustomDomainsAsync(api, created.Id, service, [], ct);
                deploys[resource] = (created.Id, deployId);
                applied[resource] = service.Env;
                render = await GenerateCheckedAsync(manifest, config, known, ct, quiet: true);
                continue;
            }

            var deploy = await UpdateServiceAsync(api, ownerId, service, current, credentialId, live, ct);
            deploys[resource] = (current.Id, deploy);
            applied[resource] = service.Env;
        }

        // Services that call each other in a cycle: the first one created had a placeholder for
        // the other's hostname. Set the real one now.
        foreach (var service in render.Services)
        {
            if (applied.TryGetValue(service.Resource, out var env) && !SameEnv(env, service.Env))
            {
                var id = live.Services[service.Name].Id;
                await api.SetEnvVarsAsync(id, service.Env, ct);
                var redeploy = await api.DeployAsync(id, service.ImagePath, ct);
                logger.LogInformation("Redeployed '{Name}' with the hostnames of services created after it.", service.Name);
                deploys[service.Resource] = (id, redeploy.Id);
            }
        }

        var results = new List<DeploymentResult>();
        foreach (var service in render.Services)
        {
            var (serviceId, deployId) = deploys[service.Resource];
            var error = deployId is null ? null : await WaitForDeployAsync(api, service, serviceId, deployId, cfg, ct);
            if (error is null && deployId is not null && live.Services[service.Name].Url is { Length: > 0 } url)
            {
                logger.LogInformation("'{Name}' is live at {Url}.", service.Name, url);
            }

            results.Add(new DeploymentResult
            {
                ServiceName = service.Resource, DeploymentId = deployId ?? serviceId, Success = error is null, Error = error
            });
        }

        results.AddRange(render.Databases.Select(d => new DeploymentResult
        {
            ServiceName = d.Resource, DeploymentId = live.Datastores.GetValueOrDefault(d.Name)?.Id, Success = true
        }));
        return results;
    }

    /// <summary>
    /// Everything apply needs before it touches a service: the environment, the databases and
    /// registry credential, what is live, and the services generated with the real hostnames and
    /// connection strings.
    /// </summary>
    private async Task<ApplyContext> PrepareApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);

        var render = await GenerateCheckedAsync(manifest, config, null, ct);
        await RenderGenerator.WriteAsync(render, outputDirectory, ct);

        var environment = await EnsureEnvironmentAsync(api, cfg, ownerId, ct);
        var live = await LoadLiveAsync(api, cfg, ownerId, render, ct, environment);
        await CheckTakenNamesAsync(api, cfg, ownerId, render, live, ct, adopt: true);
        live = await LoadLiveAsync(api, cfg, ownerId, render, ct, environment);

        var connections = await EnsureDatabasesAsync(api, cfg, ownerId, environment.Id, render, live, ct);
        var credential = await EnsureRegistryCredentialAsync(api, cfg, ownerId, config, render, ct);

        var hosts = live.Services.Values.ToDictionary(s => ResourceOf(render, s.Name), s => s.Slug, StringComparer.Ordinal);
        var known = new RenderKnownState { Hosts = hosts, Connections = connections };
        render = await GenerateCheckedAsync(manifest, config, known, ct, quiet: true);
        CheckImpossibleChanges(render, live);
        return new ApplyContext(cfg, api, ownerId, environment, live, credential, hosts, known, render);
    }

    private sealed record ApplyContext(
        RenderTargetConfig Cfg, IRenderApi Api, string OwnerId, RenderEnvironment Environment, RenderLive Live,
        RenderRegistryCredential? Credential, Dictionary<string, string> Hosts, RenderKnownState Known, GeneratedRender Render);

    /// <summary>Brings an existing service in line and deploys it when anything changed. Returns the deploy, if one started.</summary>
    private async Task<string?> UpdateServiceAsync(
        IRenderApi api, string ownerId, DesiredService service, RenderService current, string? credentialId,
        RenderLive live, CancellationToken ct)
    {
        var changed = false;
        var settingsChanged = current.Plan != service.Plan ||
                              (service.Type == RenderServiceType.Web &&
                               ((current.HealthCheckPath ?? "") != (service.HealthCheckPath ?? "") ||
                                (current.RenderSubdomainPolicy is { } policy && policy != (service.RenderSubdomain ? "enabled" : "disabled")))) ||
                              current.RegistryCredentialId != credentialId;

        // Render doesn't return the pre-deploy command, so it is sent every time; setting it alone isn't a change.
        if (settingsChanged || service.PreDeployCommand is not null)
        {
            await api.UpdateServiceAsync(current.Id, service.UpdateBody(
                ownerId, credentialId, current.RegistryCredentialId != credentialId, clearHealthCheck: current.HealthCheckPath is not null), ct);
            changed = settingsChanged;
        }

        if (current.NumInstances != service.Instances)
        {
            await api.ScaleServiceAsync(current.Id, service.Instances, ct);
            logger.LogInformation("Scaled '{Name}' to {Instances} instance(s).", service.Name, service.Instances);
        }

        if (service.Disk is { } disk)
        {
            if (current.Disk is null)
            {
                await api.AddDiskAsync(current.Id, disk.Name, disk.MountPath, disk.SizeGB, ct);
                logger.LogInformation("Added a {Size} GB disk to '{Name}' at {Path}.", disk.SizeGB, service.Name, disk.MountPath);
                changed = true;
            }
            else if (current.Disk.MountPath != disk.MountPath || current.Disk.SizeGB != disk.SizeGB)
            {
                await api.UpdateDiskAsync(current.Disk.Id, disk.MountPath, disk.SizeGB, ct);
                changed = true;
            }
        }

        var env = live.EnvVars.TryGetValue(current.Id, out var known) ? known : await api.GetEnvVarsAsync(current.Id, ct);
        if (!SameEnv(env, service.Env))
        {
            await api.SetEnvVarsAsync(current.Id, service.Env, ct);
            changed = true;
        }

        var domains = (await api.ListCustomDomainsAsync(current.Id, ct)).Select(d => d.Name).ToList();
        await AddCustomDomainsAsync(api, current.Id, service, domains, ct);

        // The settings alone don't say what runs: a deploy that failed, or a rollback, leaves them as they were sent.
        var deploys = await api.ListDeploysAsync(current.Id, RenderServing.DeploysToRead, ct);
        var outdated = RenderServing.Outdated(deploys);
        if (!changed && outdated is null && RenderServing.Image(deploys, current.ImagePath) == service.ImagePath)
        {
            logger.LogInformation("'{Name}' is up to date.", service.Name);
            return null;
        }

        if (!changed && outdated is not null)
        {
            logger.LogInformation("'{Name}' doesn't run its current settings ({Reason}).", service.Name, outdated);
        }

        var deploy = await api.DeployAsync(current.Id, service.ImagePath, ct);
        logger.LogInformation("Deploying '{Name}' ({Deploy}).", service.Name, deploy.Id);
        return deploy.Id;
    }

    private async Task AddCustomDomainsAsync(IRenderApi api, string serviceId, DesiredService service, IReadOnlyList<string> existing, CancellationToken ct)
    {
        foreach (var domain in service.CustomDomains.Where(d => !existing.Contains(d, StringComparer.OrdinalIgnoreCase)))
        {
            await api.AddCustomDomainAsync(serviceId, domain, ct);
            logger.LogInformation("Added custom domain {Domain} to '{Name}'; Render serves it once its DNS record points at the service.",
                domain, service.Name);
        }
    }

    private async Task<string?> WaitForDeployAsync(
        IRenderApi api, DesiredService service, string serviceId, string deployId, RenderTargetConfig cfg, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddMinutes(cfg.DeployTimeoutMinutes);
        var deploy = await api.GetDeployAsync(serviceId, deployId, ct);
        var last = "";
        while (deploy is { IsFinished: false } && DateTimeOffset.UtcNow < deadline)
        {
            if (deploy.Status != last)
            {
                logger.LogInformation("{Name}: deploy {Id} {Status}", service.Name, deploy.Id, deploy.Status);
                last = deploy.Status;
            }

            await Task.Delay(PollInterval, ct);
            deploy = await api.GetDeployAsync(serviceId, deployId, ct) ?? deploy;
        }

        return deploy switch
        {
            null => $"Render has no deploy {deployId} for '{service.Name}'.",
            { Succeeded: true } => null,
            { IsFinished: true } => $"deploy {deploy.Id} ended in {deploy.Status}. See the service's events and logs in the Render Dashboard " +
                                    $"(deployify logs {service.Resource}).",
            _ => $"deploy {deploy.Id} was still {deploy.Status} after {cfg.DeployTimeoutMinutes} minutes; it may still finish. " +
                 "Check the service in the Render Dashboard."
        };
    }

    // ── Databases and credentials ────────────────────────────────────────────

    /// <summary>Creates the databases that are missing, waits until all are available, and returns how to reach each.</summary>
    private async Task<Dictionary<string, RenderDbConnection>> EnsureDatabasesAsync(
        IRenderApi api, RenderTargetConfig cfg, string ownerId, string environmentId, GeneratedRender render, RenderLive live,
        CancellationToken ct)
    {
        var connections = new Dictionary<string, RenderDbConnection>(StringComparer.Ordinal);
        foreach (var db in render.Databases)
        {
            if (!live.Datastores.TryGetValue(db.Name, out var store))
            {
                var body = db.CreateBody(ownerId, environmentId, cfg.Region, cfg.DatabaseIpAllowList);
                store = db.IsPostgres ? await api.CreatePostgresAsync(body, ct) : await api.CreateKeyValueAsync(body, ct);
                live.Datastores[db.Name] = store;
                logger.LogInformation("Creating {Description} '{Name}' for {Resource}; this usually takes a few minutes.",
                    db.Description, db.Name, db.Resource);
            }

            var deadline = DateTimeOffset.UtcNow.AddMinutes(cfg.DatabaseTimeoutMinutes);
            while (!store.IsAvailable)
            {
                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException(
                        $"'{db.Name}' was still {store.Status} after {cfg.DatabaseTimeoutMinutes} minutes. Run apply again once it is available.");
                }

                await Task.Delay(PollInterval, ct);
                store = (db.IsPostgres ? await api.GetPostgresAsync(store.Id, ct) : await api.GetKeyValueAsync(store.Id, ct))
                        ?? throw new InvalidOperationException($"'{db.Name}' disappeared while Deployify waited for it.");
            }

            var info = db.IsPostgres ? await api.GetPostgresConnectionAsync(store.Id, ct) : await api.GetKeyValueConnectionAsync(store.Id, ct);
            connections[db.Resource] = RenderDbConnection.Parse(info.InternalConnectionString, db.Kind);
        }

        return connections;
    }

    /// <summary>
    /// The registry credential services pull with: the one named by RegistryCredential, or the
    /// one Deployify keeps from RegistryCredentialsVariable. Null when neither is set.
    /// </summary>
    private async Task<RenderRegistryCredential?> EnsureRegistryCredentialAsync(
        IRenderApi api, RenderTargetConfig cfg, string ownerId, EnvironmentConfig config, GeneratedRender render, CancellationToken ct)
    {
        if (cfg.RegistryCredential is { Length: > 0 } name)
        {
            return await api.FindRegistryCredentialAsync(ownerId, name, ct)
                   ?? throw new InvalidOperationException($"There is no registry credential '{name}' in the Render workspace.");
        }

        if (cfg.RegistryCredentialsVariable is not { Length: > 0 } variable || string.IsNullOrWhiteSpace(config.ContainerRegistry))
        {
            return null;
        }

        var value = GetVariable(variable);
        var colon = value?.IndexOf(':') ?? -1;
        if (value is null || colon <= 0)
        {
            throw new InvalidOperationException($"Set {variable} to username:token for the registry Render pulls Deployify's images from.");
        }

        var host = RenderNames.RegistryHost(RenderNames.ImagePath(config.ContainerRegistry.TrimEnd('/') + "/probe", null));
        var registry = RenderNames.CredentialRegistry(host) ?? throw new InvalidOperationException(
            $"Render keeps credentials for Docker Hub, GHCR, GitLab, Amazon ECR and Google Artifact Registry only, not '{host}'.");
        var credentialName = render.Prefix + "registry";
        var existing = await api.FindRegistryCredentialAsync(ownerId, credentialName, ct);
        return await api.SaveRegistryCredentialAsync(existing?.Id, ownerId, credentialName, registry, value[..colon], value[(colon + 1)..], ct);
    }

    /// <summary>A credential is used for the images in the registry it is for.</summary>
    private static string? CredentialFor(RenderRegistryCredential? credential, DesiredService service)
        => credential is not null && RenderNames.CredentialRegistry(RenderNames.RegistryHost(service.ImagePath)) == credential.Registry
            ? credential.Id
            : null;

    // ── Publish ──────────────────────────────────────────────────────────────

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
    {
        if (manifest.Resources.Values.Any(r => r.IsDeployable && r.IsBuiltImage) && string.IsNullOrWhiteSpace(config.ContainerRegistry))
        {
            throw new InvalidOperationException(
                "Set ContainerRegistry (for example ghcr.io/<owner>) so Render can pull the images Deployify builds. " +
                "For a private registry, set TargetConfig.render.RegistryCredentialsVariable too.");
        }

        return publisher.PublishAsync(manifest, config, appHostDirectory, ct);
    }

    // ── Explain and graph ────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var render = await GenerateRenderAsync(manifest, config, null, ct);
        var services = render.Services.Select(s =>
        {
            var (image, tag, digest) = RenderNames.SplitImage(s.ImagePath);
            var info = new Dictionary<string, string>
            {
                ["render"] = $"{s.ApiType} '{s.Name}' in {render.Project}/{render.Environment}",
                ["plan"] = s.Plan
            };
            if (s.HealthCheckPath is { } path)
            {
                info["healthCheck"] = path;
            }

            if (s.Disk is { } disk)
            {
                info["disk"] = $"{disk.SizeGB} GB at {disk.MountPath}";
            }

            return new ServiceExplanation
            {
                Name = s.Resource,
                Image = image,
                ImageTag = tag ?? digest,
                Count = s.Instances,
                Env = new Dictionary<string, string>(s.DisplayEnv),
                Ports = [.. s.Ports.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))],
                Dependencies = [.. s.Dependencies],
                AdditionalInfo = info
            };
        });
        var databases = render.Databases.Select(d => new ServiceExplanation
        {
            Name = d.Resource,
            AdditionalInfo = new Dictionary<string, string> { ["render"] = $"{d.Description} '{d.Name}'" }
        });
        return [.. services, .. databases];
    }

    /// <summary>Edges from what a service uses to the service: <c>From</c> deploys before <c>To</c>.</summary>
    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var render = await GenerateRenderAsync(manifest, config, null, ct);
        var known = render.Services.Select(s => s.Resource).Concat(render.Databases.Select(d => d.Resource)).ToHashSet(StringComparer.Ordinal);
        var children = render.Databases.SelectMany(d => d.Children.Keys.Select(c => (Child: c, Server: d.Resource)))
            .ToDictionary(x => x.Child, x => x.Server, StringComparer.Ordinal);
        return
        [
            .. render.Services.SelectMany(s => s.Dependencies
                .Select(d => children.GetValueOrDefault(d) ?? d)
                .Where(known.Contains)
                .Distinct()
                .Select(d => new ServiceDependency { From = d, To = s.Resource }))
        ];
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<GeneratedRender> GenerateRenderAsync(
        AspireManifest manifest, EnvironmentConfig config, RenderKnownState? known, CancellationToken ct, bool quiet = false)
    {
        var render = await _generator.GenerateAsync(manifest, config, RenderTargetConfig.From(config), known, GetVariable, ct);
        if (!quiet)
        {
            foreach (var warning in render.Warnings)
            {
                logger.LogWarning("{Warning}", warning);
            }
        }

        return render;
    }

    /// <summary>Generates and refuses to go on when the app can't be deployed as configured.</summary>
    private async Task<GeneratedRender> GenerateCheckedAsync(
        AspireManifest manifest, EnvironmentConfig config, RenderKnownState? known, CancellationToken ct, bool quiet = false)
    {
        var render = await GenerateRenderAsync(manifest, config, known, ct, quiet);
        if (render.Problems.Count > 0)
        {
            throw new InvalidOperationException(
                "The app can't be deployed to Render as configured:" + Environment.NewLine +
                string.Join(Environment.NewLine, render.Problems.Select(p => "  - " + p)));
        }

        return render;
    }

    /// <summary>The workspace: OwnerId, or the only one the key can see.</summary>
    internal static async Task<string> ResolveOwnerAsync(IRenderApi api, RenderTargetConfig cfg, CancellationToken ct)
    {
        if (cfg.OwnerId is { Length: > 0 } id)
        {
            return id;
        }

        var owners = await api.ListOwnersAsync(ct);
        return owners.Count switch
        {
            1 => owners[0].Id,
            0 => throw new InvalidOperationException("The Render API key can't see any workspace."),
            _ => throw new InvalidOperationException(
                "The Render API key can see several workspaces; set TargetConfig.render.OwnerId to one of: " +
                string.Join(", ", owners.Select(o => $"{o.Id} ({o.Name})")) + ".")
        };
    }

    private static async Task<RenderEnvironment?> FindEnvironmentAsync(IRenderApi api, RenderTargetConfig cfg, string ownerId, CancellationToken ct)
        => await api.FindProjectAsync(ownerId, cfg.Project, ct) is { } project
            ? await api.FindEnvironmentAsync(project.Id, cfg.EffectiveEnvironment, ct)
            : null;

    private async Task<RenderEnvironment> EnsureEnvironmentAsync(IRenderApi api, RenderTargetConfig cfg, string ownerId, CancellationToken ct)
    {
        var project = await api.FindProjectAsync(ownerId, cfg.Project, ct);
        if (project is not null && await api.FindEnvironmentAsync(project.Id, cfg.EffectiveEnvironment, ct) is { } environment)
        {
            return environment;
        }

        if (!cfg.CreateProject)
        {
            throw new InvalidOperationException(
                $"Render project '{cfg.Project}' has no environment '{cfg.EffectiveEnvironment}', and CreateProject is false.");
        }

        if (project is null)
        {
            project = await api.CreateProjectAsync(ownerId, cfg.Project, cfg.EffectiveEnvironment, ct);
            logger.LogInformation("Created Render project '{Project}' with environment '{Environment}'.", cfg.Project, cfg.EffectiveEnvironment);
            return await api.FindEnvironmentAsync(project.Id, cfg.EffectiveEnvironment, ct)
                   ?? throw new InvalidOperationException($"Render created project '{cfg.Project}' but not its environment.");
        }

        logger.LogInformation("Created Render environment '{Environment}' in project '{Project}'.", cfg.EffectiveEnvironment, cfg.Project);
        return await api.CreateEnvironmentAsync(project.Id, cfg.EffectiveEnvironment, ct);
    }

    /// <summary>
    /// What exists: the environment's services (with variables and custom domains of the ones
    /// Deployify deploys) and the databases by name.
    /// </summary>
    private static async Task<RenderLive> LoadLiveAsync(
        IRenderApi api, RenderTargetConfig cfg, string ownerId, GeneratedRender render, CancellationToken ct,
        RenderEnvironment? environment = null)
    {
        environment ??= await FindEnvironmentAsync(api, cfg, ownerId, ct);
        var live = new RenderLive { OwnerId = ownerId, Environment = environment };
        if (environment is null)
        {
            return live;
        }

        var wanted = render.Services.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var service in await api.ListServicesAsync(ownerId, environment.Id, ct))
        {
            live.Services[service.Name] = service;
            if (wanted.Contains(service.Name))
            {
                live.EnvVars[service.Id] = await api.GetEnvVarsAsync(service.Id, ct);
                if (service.Type == "web_service")
                {
                    live.CustomDomains[service.Id] = [.. (await api.ListCustomDomainsAsync(service.Id, ct)).Select(d => d.Name)];
                }
            }
        }

        foreach (var db in render.Databases)
        {
            var store = db.IsPostgres ? await api.FindPostgresAsync(ownerId, db.Name, ct) : await api.FindKeyValueAsync(ownerId, db.Name, ct);
            if (store is not null && store.EnvironmentId == environment.Id)
            {
                live.Datastores[db.Name] = store;
            }
        }

        return live;
    }

    /// <summary>
    /// Services and databases of the same name outside the environment. Deployify won't touch
    /// them unless the resource is in Adopt; with <paramref name="adopt"/>, those are moved in.
    /// </summary>
    private async Task CheckTakenNamesAsync(
        IRenderApi api, RenderTargetConfig cfg, string ownerId, GeneratedRender render, RenderLive live, CancellationToken ct,
        bool adopt = false)
    {
        var taken = new List<string>();
        var move = new List<(string Resource, string Id)>();
        foreach (var service in render.Services.Where(s => !live.Services.ContainsKey(s.Name)))
        {
            foreach (var other in await api.FindServicesAsync(ownerId, service.Name, ct))
            {
                if (cfg.Adopt.Contains(service.Resource))
                {
                    move.Add((service.Resource, other.Id));
                }
                else
                {
                    taken.Add($"{service.Resource}: a service named '{service.Name}' already exists outside {cfg.Project}/{cfg.EffectiveEnvironment} ({other.Id}).");
                }
            }
        }

        foreach (var db in render.Databases.Where(d => !live.Datastores.ContainsKey(d.Name)))
        {
            var other = db.IsPostgres ? await api.FindPostgresAsync(ownerId, db.Name, ct) : await api.FindKeyValueAsync(ownerId, db.Name, ct);
            if (other is null)
            {
                continue;
            }

            if (cfg.Adopt.Contains(db.Resource))
            {
                move.Add((db.Resource, other.Id));
            }
            else
            {
                taken.Add($"{db.Resource}: '{db.Name}' already exists outside {cfg.Project}/{cfg.EffectiveEnvironment} ({other.Id}).");
            }
        }

        if (taken.Count > 0)
        {
            throw new InvalidOperationException(
                "Deployify only changes what is in its Render environment:" + Environment.NewLine +
                string.Join(Environment.NewLine, taken.Select(t => "  - " + t)) + Environment.NewLine +
                "Add the resource to TargetConfig.render.Adopt to take it over, or set NamePrefix so the names differ.");
        }

        if (move.Count == 0)
        {
            return;
        }

        if (!adopt || live.Environment is null)
        {
            foreach (var (resource, _) in move)
            {
                logger.LogInformation("Apply will move {Resource} into {Project}/{Environment} (Adopt).", resource, cfg.Project, cfg.EffectiveEnvironment);
            }

            return;
        }

        await api.AddToEnvironmentAsync(live.Environment.Id, [.. move.Select(m => m.Id)], ct);
        logger.LogInformation("Moved {Resources} into {Project}/{Environment}.",
            string.Join(", ", move.Select(m => m.Resource)), cfg.Project, cfg.EffectiveEnvironment);
    }

    /// <summary>Changes Render can't make to an existing service; stopping is better than half an apply.</summary>
    private static void CheckImpossibleChanges(GeneratedRender render, RenderLive live)
    {
        var problems = new List<string>();
        foreach (var service in render.Services)
        {
            if (!live.Services.TryGetValue(service.Name, out var current))
            {
                continue;
            }

            if (current.Type != service.ApiType)
            {
                problems.Add($"{service.Resource}: '{service.Name}' is a {current.Type} on Render, and Render can't change it into a {service.ApiType}. " +
                             $"Delete it (deployify destroy --service {service.Resource}) and apply again, or set Services.{service.Resource}.Type.");
            }

            if (current.Region is { } region && region != render.Region)
            {
                problems.Add($"{service.Resource}: '{service.Name}' runs in {region}, and Render can't move it to {render.Region}.");
            }

            if (service.Disk is { } disk && current.Disk is { } have && disk.SizeGB < have.SizeGB)
            {
                problems.Add($"{service.Resource}: its disk is {have.SizeGB} GB, and Render disks can't shrink to {disk.SizeGB} GB.");
            }

            if (service.Disk is null && current.Disk is not null)
            {
                problems.Add($"{service.Resource}: '{service.Name}' has a disk that the AppHost no longer asks for. Deployify won't delete data; " +
                             "remove the disk in the Render Dashboard first.");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Render can't make these changes:" + Environment.NewLine + string.Join(Environment.NewLine, problems.Select(p => "  - " + p)));
        }
    }

    /// <summary>How to reach the databases that exist and are available, by resource.</summary>
    private static async Task<Dictionary<string, RenderDbConnection>> LoadConnectionsAsync(
        IRenderApi api, GeneratedRender render, RenderLive live, CancellationToken ct)
    {
        var connections = new Dictionary<string, RenderDbConnection>(StringComparer.Ordinal);
        foreach (var db in render.Databases)
        {
            if (live.Datastores.TryGetValue(db.Name, out var store) && store.IsAvailable)
            {
                var info = db.IsPostgres ? await api.GetPostgresConnectionAsync(store.Id, ct) : await api.GetKeyValueConnectionAsync(store.Id, ct);
                connections[db.Resource] = RenderDbConnection.Parse(info.InternalConnectionString, db.Kind);
            }
        }

        return connections;
    }

    /// <summary>The Aspire resource a Render service name belongs to.</summary>
    private static string ResourceOf(GeneratedRender render, string name)
        => render.Services.FirstOrDefault(s => s.Name == name)?.Resource ?? RenderDiff.ResourceOf(name, render.Prefix);

    /// <summary>The services, each after the services it uses (cycles are broken in manifest order).</summary>
    internal static List<string> DependencyOrder(IReadOnlyList<DesiredService> services)
    {
        var byResource = services.ToDictionary(s => s.Resource, StringComparer.Ordinal);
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

        foreach (var service in services)
        {
            Visit(service.Resource);
        }

        return order;
    }

    private static bool SameEnv(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>One plan line per service: several changed fields of one service are one update.</summary>
    private static IEnumerable<DiffEntry> Collapse(IEnumerable<DiffEntry> entries)
        => entries.GroupBy(e => e.ServiceName).Select(g => g.First());

    private IRenderApi Api(RenderTargetConfig cfg)
        => Client(cfg.ReadToken(GetVariable) ?? throw new InvalidOperationException(MissingToken(cfg)));

    /// <summary>One client per key for the life of the plugin, so connections are reused.</summary>
    private IRenderApi Client(string token) => _clients.GetOrAdd(token, ApiFactory);

    private static string MissingToken(RenderTargetConfig cfg)
        => $"Set {cfg.TokenVariable} to a Render API key (create one under Account Settings → API Keys in the Render Dashboard).";
}
