using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Render;

/// <summary>
/// Health-gated rollouts: one service at a time, each watched until its deploy goes live. Render
/// keeps the previous deploy serving while a new one fails to build, start or pass its health
/// check, which counts as reverted by the platform. A service that went live and must be undone
/// is rolled back to the deploy that served before, which brings back its image, start command,
/// instance count and environment variables. Databases aren't deployed, so they are healthy as
/// soon as they exist.
/// </summary>
public sealed partial class RenderDeploymentTarget : IRolloutTarget
{
    /// <summary>The revision a database's rollout reports: databases don't deploy, so there is nothing to watch.</summary>
    private const string DatabaseRevision = "database:";

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        if (await FindServiceAsync(api, cfg, service, ct) is not { } current)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var serving = (await api.ListDeploysAsync(current.Id, 20, ct)).FirstOrDefault(d => d.Status == "live");
        return new ServiceSnapshot { ServiceName = service, Existed = true, Revision = serving?.Id };
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        ApplyContext context;
        try
        {
            context = await PrepareApplyAsync(manifest, config, outputDirectory, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or RenderApiException)
        {
            return Failed(service, ex.Message);
        }

        var (_, api, ownerId, environment, live, credential, hosts, _, render) = context;
        if (render.Databases.Any(d => d.Resource == service))
        {
            // Created (or found) while preparing, like apply does.
            return new AppliedRevision { ServiceName = service, Success = true, Revision = DatabaseRevision + service };
        }

        if (render.Services.FirstOrDefault(s => s.Resource == service) is not { } desired)
        {
            return Failed(service, $"{service} isn't deployed to Render.");
        }

        var credentialId = CredentialFor(credential, desired);
        try
        {
            if (!live.Services.TryGetValue(desired.Name, out var current))
            {
                var (created, deployId) = await api.CreateServiceAsync(
                    desired.CreateBody(ownerId, environment.Id, context.Cfg.Region, credentialId), ct);
                logger.LogInformation("Created Render {Type} '{Name}' ({Id}).", desired.ApiType, desired.Name, created.Id);
                hosts[service] = created.Slug;
                await AddCustomDomainsAsync(api, created.Id, desired, [], ct);
                deployId ??= (await api.ListDeploysAsync(created.Id, 1, ct)).FirstOrDefault()?.Id;
                return deployId is null
                    ? Failed(service, $"Render created '{desired.Name}' but started no deploy.")
                    : new AppliedRevision { ServiceName = service, Success = true, Revision = deployId };
            }

            var deploy = await UpdateServiceAsync(api, ownerId, desired, current, credentialId, live, ct);
            if (deploy is not null)
            {
                return new AppliedRevision { ServiceName = service, Success = true, Revision = deploy };
            }

            // Nothing changed: the deploy that serves now is the one to watch.
            var serving = (await api.ListDeploysAsync(current.Id, 20, ct)).FirstOrDefault(d => d.Status == "live")
                          ?? (await api.ListDeploysAsync(current.Id, 1, ct)).FirstOrDefault();
            return serving is null
                ? Failed(service, $"'{desired.Name}' has no deploy to watch.")
                : new AppliedRevision { ServiceName = service, Success = true, Revision = serving.Id };
        }
        catch (RenderApiException ex) when (ex.IsRejection)
        {
            return Failed(service, ex.Message);
        }
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        if (revision.StartsWith(DatabaseRevision, StringComparison.Ordinal))
        {
            return HealthObservation.Healthy("database ready");
        }

        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        if (await FindServiceAsync(api, cfg, service, ct) is not { } current)
        {
            return HealthObservation.Failed($"Render service '{cfg.NameOf(service)}' is gone.");
        }

        if (await api.GetDeployAsync(current.Id, revision, ct) is not { } deploy)
        {
            return HealthObservation.Failed($"Render has no deploy {revision} for '{current.Name}'.");
        }

        if (deploy.Succeeded)
        {
            return HealthObservation.Healthy($"deploy {revision} is {deploy.Status}");
        }

        if (!deploy.IsFinished)
        {
            return HealthObservation.Progressing($"deploy {revision}: {deploy.Status}");
        }

        // A deploy that fails never takes over: the one that served before keeps serving.
        var serving = (await api.ListDeploysAsync(current.Id, 20, ct))
            .FirstOrDefault(d => d.Id != revision && d.Status == "live");
        return serving is not null
            ? HealthObservation.Reverted($"deploy {revision} ended in {deploy.Status}; Render kept {serving.Id} live", serving.Id)
            : HealthObservation.Failed($"deploy {revision} ended in {deploy.Status}");
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var current = await FindServiceAsync(api, cfg, snapshot.ServiceName, ct);
        if (current is null)
        {
            return null; // a database, or a service that is gone already
        }

        if (!snapshot.Existed)
        {
            // A new service: take it away again. Its databases stay, as apply would have left them.
            await api.DeleteServiceAsync(current.Id, ct);
            logger.LogInformation("Deleted Render service '{Name}', which this rollout created.", current.Name);
            return null;
        }

        if (snapshot.Revision is null)
        {
            return null; // nothing served before: there is no earlier deploy to go back to
        }

        var deploys = await api.ListDeploysAsync(current.Id, 20, ct);
        if (deploys.FirstOrDefault(d => d.Status == "live")?.Id == snapshot.Revision &&
            deploys.FirstOrDefault() is { } newest && (newest.Id == snapshot.Revision || newest.IsFinished))
        {
            return snapshot.Revision; // already back, and nothing newer is on its way
        }

        var rollback = await api.RollbackAsync(current.Id, snapshot.Revision, ct);
        logger.LogInformation("Rolled '{Name}' back to deploy {Deploy} ({Rollback}).", current.Name, snapshot.Revision, rollback.Id);
        return rollback.Id;
    }

    /// <summary>False: a deploy that fails never takes over, and <see cref="ObserveAsync"/> reports that.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    public Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        return Task.FromResult(cfg.ReadToken(GetVariable) is null ? MissingToken(cfg) : null);
    }

    /// <summary>The service a resource was deployed as, in this environment; null for a database or when there is none.</summary>
    private async Task<RenderService?> FindServiceAsync(IRenderApi api, RenderTargetConfig cfg, string resource, CancellationToken ct)
    {
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);
        if (await FindEnvironmentAsync(api, cfg, ownerId, ct) is not { } environment)
        {
            return null;
        }

        var services = await api.ListServicesAsync(ownerId, environment.Id, ct);
        return services.FirstOrDefault(s => s.Name == cfg.NameOf(resource))
               ?? services.FirstOrDefault(s => RenderDiff.ResourceOf(s.Name, cfg.EffectivePrefix) == resource);
    }

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
