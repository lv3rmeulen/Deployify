using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Railway;

/// <summary>
/// Health-gated rollouts: one service at a time, each a change set of its own, watched until its
/// new deployment succeeds. Railway keeps the previous deployment serving while a new one fails
/// its health check, which counts as reverted by the platform; a deployment that crashes after
/// taking over is rolled back to the previous one with <c>deploymentRollback</c>.
/// </summary>
public sealed partial class RailwayDeploymentTarget : IRolloutTarget
{
    /// <summary>The revision a bucket's rollout reports: buckets don't deploy, so there is nothing to watch.</summary>
    private const string BucketRevision = "bucket:";

    /// <summary>How long a rollout waits for Railway to start the deployment a change set asked for.</summary>
    internal TimeSpan DeploymentStartTimeout { get; init; } = TimeSpan.FromMinutes(2);

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        if (scope.EnvironmentId is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var live = new LiveEnvironment(await api.GetEnvironmentAsync(scope.EnvironmentId, ct), await api.ListServicesAsync(scope.ProjectId, ct));
        if (live.Service(service) is not { } existing)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var deployments = await api.ListDeploymentsAsync(scope.EnvironmentId, existing.Id, 10, ct);
        var serving = deployments.FirstOrDefault(d => d.Succeeded);
        var snapshot = new ServiceSnapshot { ServiceName = service, Existed = true, Revision = serving?.DeploymentId };
        if (live.Config(existing)["source"]?["image"]?.GetValue<string>() is { } image)
        {
            snapshot.Data["image"] = image;
        }

        return snapshot;
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        var resource = app.Deployables.FirstOrDefault(r => r.Name == service);
        if (resource is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = $"{service} isn't deployed to Railway." };
        }

        var plan = await PlanChangesAsync(app, cfg, ct);
        if (plan.Scope.EnvironmentId is null)
        {
            await plan.Api.CreateEnvironmentAsync(plan.Scope.ProjectId, cfg.EffectiveEnvironment, ct);
            ForgetScope(cfg);
            app = await GenerateCheckedAsync(manifest, config, cfg, ct);
            resource = app.Deployables.First(r => r.Name == service);
            plan = await PlanChangesAsync(app, cfg, ct);
        }

        try
        {
            CheckCanApply(plan);
        }
        catch (InvalidOperationException ex)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
        }

        var api = plan.Api;
        var envId = plan.Live.Snapshot.Id;
        var mine = plan.Previewed.OfType<JsonObject>().Where(c => BelongsTo(c, resource)).ToList();
        var before = (await api.ListLatestDeploymentsAsync(envId, ct)).FirstOrDefault(d => d.ServiceName == service);

        if (mine.Count > 0 || plan.Local.NeedsClaim)
        {
            var changeSet = (JsonObject)plan.Local.ChangeSet.DeepClone();
            changeSet["changes"] = new JsonArray([.. mine.Select(c => c.DeepClone())]);

            // Claim only what exists or what this change set creates: the other services come with their own rollouts.
            var created = mine.Where(c => c["kind"]?.GetValue<string>() == "resource.create")
                .Select(c => c["address"]?.GetValue<string>()).OfType<string>().ToHashSet(StringComparer.Ordinal);
            changeSet["declared"] = new JsonArray([
                .. changeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>())
                    .Where(a => created.Contains(a) || ExistsLive(plan.Live, a))
                    .Select(a => (JsonNode)a)
            ]);
            try
            {
                await ApplyChangeSetAsync(api, envId, changeSet, plan.Live.Snapshot.ConfigEtag, cfg, ct);
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
            }
        }

        await SetUpDomainsAsync(api, plan, app, service, ct);

        if (resource.Type == "bucket")
        {
            return new AppliedRevision { ServiceName = service, Success = true, Revision = BucketRevision + service };
        }

        if (mine.Count == 0)
        {
            // Nothing to roll out: the deployment that serves now is the one to watch.
            return new AppliedRevision { ServiceName = service, Success = true, Revision = before?.DeploymentId };
        }

        var deadline = Now() + DeploymentStartTimeout;
        while (true)
        {
            var latest = (await api.ListLatestDeploymentsAsync(envId, ct)).FirstOrDefault(d => d.ServiceName == service);
            if (latest?.DeploymentId is { } id && id != before?.DeploymentId)
            {
                return new AppliedRevision { ServiceName = service, Success = true, Revision = id };
            }

            if (Now() >= deadline)
            {
                return new AppliedRevision
                {
                    ServiceName = service, Success = false,
                    Error = $"Railway applied the change set, but no new deployment of {service} started within {DeploymentStartTimeout.TotalMinutes:0} minutes."
                };
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    private static bool ExistsLive(LiveEnvironment live, string address)
    {
        var dot = address.IndexOf('.');
        return dot > 0 && live.Id(address[..dot], address[(dot + 1)..]) is not null;
    }

    /// <summary>A change is part of a resource's rollout when it's the resource's, or its volume's.</summary>
    private static bool BelongsTo(JsonObject change, RailwayResource resource)
    {
        var address = change["address"]?.GetValue<string>();
        return address == resource.Address || (resource.VolumeName is { } volume && address == $"volume.{volume}");
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        if (revision.StartsWith(BucketRevision, StringComparison.Ordinal))
        {
            return HealthObservation.Healthy("bucket created");
        }

        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        var deployment = await api.GetDeploymentAsync(revision, ct);
        if (deployment is null)
        {
            return HealthObservation.Failed($"Railway doesn't know deployment {revision}.");
        }

        if (deployment.Succeeded)
        {
            return HealthObservation.Healthy($"deployment {revision} is {deployment.Status}");
        }

        if (deployment.InProgress)
        {
            return HealthObservation.Progressing(deployment.Status);
        }

        // A deployment that failed before taking over leaves the previous one serving.
        if (deployment.Status == "FAILED" && scope.EnvironmentId is { } envId && deployment.ServiceId.Length > 0)
        {
            var serving = (await api.ListDeploymentsAsync(envId, deployment.ServiceId, 10, ct))
                .FirstOrDefault(d => d.DeploymentId != revision && d.Succeeded);
            if (serving is not null)
            {
                return HealthObservation.Reverted(
                    $"deployment {revision} failed; Railway kept {serving.DeploymentId} serving", serving.DeploymentId);
            }
        }

        return HealthObservation.Failed($"deployment {revision} ended as {deployment.Status}");
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        if (scope.EnvironmentId is null)
        {
            return null;
        }

        var envId = scope.EnvironmentId;
        var latest = (await api.ListLatestDeploymentsAsync(envId, ct)).FirstOrDefault(d => d.ServiceName == snapshot.ServiceName);

        if (!snapshot.Existed || snapshot.Revision is null)
        {
            // A new service: take its deployment out of service, and keep the service for the next try.
            if (latest?.DeploymentId is { } id && !latest.Failed)
            {
                await api.RemoveDeploymentAsync(id, ct);
                logger.LogInformation("Took deployment {Deployment} of {Service} out of service.", id, snapshot.ServiceName);
            }

            return null;
        }

        if (latest?.DeploymentId == snapshot.Revision && latest.Succeeded)
        {
            return snapshot.Revision; // already back
        }

        await api.RollbackDeploymentAsync(snapshot.Revision, ct);
        logger.LogInformation("Rolled {Service} back to deployment {Deployment}.", snapshot.ServiceName, snapshot.Revision);

        // The rollback runs as a new deployment; wait for it to appear, then let the engine watch it.
        var deadline = Now() + DeploymentStartTimeout;
        while (Now() < deadline)
        {
            var current = (await api.ListLatestDeploymentsAsync(envId, ct)).FirstOrDefault(d => d.ServiceName == snapshot.ServiceName);
            if (current?.DeploymentId is { } id && id != latest?.DeploymentId)
            {
                return id;
            }

            await Task.Delay(PollInterval, ct);
        }

        return null;
    }

    /// <summary>
    /// False: Railway doesn't undo a deployment that crashes after taking over. A deployment that
    /// fails its health check never takes over; <see cref="ObserveAsync"/> reports that case.
    /// </summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    public Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        return Task.FromResult(cfg.ReadToken(GetVariable) is null ? MissingToken(cfg) : null);
    }
}
