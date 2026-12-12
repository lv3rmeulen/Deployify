using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.DigitalOcean;

/// <summary>
/// Health-gated rollouts. App Platform deploys a whole app at a time, so a rollout updates the app
/// once per component: the live spec with that one component (and its routes) replaced by the
/// generated one, so each deployment changes one service and its health is that service's.
/// App Platform keeps the previous deployment live when a new one fails its health checks, which
/// counts as reverted by the platform. A component that went live and must be undone is put back
/// as it was in the deployment that served before the rollout, again as a deployment of its own.
/// </summary>
public sealed partial class DoDeploymentTarget : IRolloutTarget
{
    private static readonly string[] ComponentArrays = ["services", "workers", "jobs", "static_sites", "functions", "databases"];
    private static readonly string[] RunnableArrays = ["services", "workers", "jobs", "static_sites", "functions"];

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = DoTargetConfig.From(config);
        var api = Api(cfg);
        var app = await api.FindAppAsync(cfg.EffectiveAppName, ct);
        var component = Names.Component(service);
        if (app is null || FindComponent(await ServingSpecAsync(api, app, ct), component) is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        return new ServiceSnapshot { ServiceName = service, Existed = true, Revision = app.ActiveDeploymentId };
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var cfg = DoTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, ct);
        await AppSpecGenerator.WriteAsync(app, outputDirectory, ct);
        if (app.Components.FirstOrDefault(c => c.Resource == service) is not { } generated)
        {
            return Failed(service, $"{service} isn't deployed to App Platform.");
        }

        var api = Api(cfg);
        var desired = app.Spec.ToJson();
        var existing = await api.FindAppAsync(app.Spec.Name, ct);

        // One deployment at a time: a new one would cancel the one still rolling out.
        if (existing?.PendingDeploymentId is { } pending)
        {
            var before = await WaitForDeploymentAsync(api, existing, cfg, ct);
            if (before is { IsFinished: false })
            {
                return Failed(service, $"deployment {pending} of '{existing.Name}' is still {before.Phase}; " +
                                       $"{service} isn't deployed on top of it.");
            }

            existing = await api.FindAppAsync(app.Spec.Name, ct) ?? existing;
        }

        var clusters = await EnsureClustersAsync(api, app, cfg, ct, onlyResource: service);
        var spec = existing is null ? Skeleton(desired) : await ServingSpecAsync(api, existing, ct);
        if (!Merge(spec, desired, generated.Component) && existing is not null)
        {
            // Nothing changed for this component: the deployment that serves now is the one to watch.
            var serving = existing.ActiveDeploymentId ?? (await api.GetLatestDeploymentAsync(existing.Id, ct))?.Id;
            return serving is null
                ? Failed(service, $"'{existing.Name}' has no deployment to watch.")
                : new AppliedRevision { ServiceName = service, Success = true, Revision = serving };
        }

        DoApp deployed;
        try
        {
            if (existing is null)
            {
                deployed = await api.CreateAppAsync(spec, cfg.ProjectId, ct);
                logger.LogInformation("Created App Platform app '{App}' ({Id}) with {Service}.", app.Spec.Name, deployed.Id, service);
                await AllowAppAsync(api, clusters, deployed.Id, ct);
            }
            else
            {
                await AllowAppAsync(api, clusters, existing.Id, ct);
                deployed = await api.UpdateAppAsync(existing.Id, spec, ct);
                logger.LogInformation("Updated {Service} in App Platform app '{App}'.", service, app.Spec.Name);
            }
        }
        catch (DoApiException ex) when (ex.IsRejection)
        {
            return Failed(service, ex.Message);
        }

        var revision = deployed.PendingDeploymentId ?? (await api.GetLatestDeploymentAsync(deployed.Id, ct))?.Id;
        return revision is null
            ? Failed(service, $"App Platform updated '{deployed.Name}' but started no deployment.")
            : new AppliedRevision { ServiceName = service, Success = true, Revision = revision };
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = DoTargetConfig.From(config);
        var api = Api(cfg);
        if (await api.FindAppAsync(cfg.EffectiveAppName, ct) is not { } app)
        {
            return HealthObservation.Failed($"App Platform app '{cfg.EffectiveAppName}' is gone.");
        }

        if (await api.GetDeploymentAsync(app.Id, revision, ct) is not { } deployment)
        {
            return HealthObservation.Failed($"App Platform doesn't know deployment {revision}.");
        }

        if (deployment.Succeeded)
        {
            return HealthObservation.Healthy($"deployment {revision} is {deployment.Phase}");
        }

        if (!deployment.IsFinished)
        {
            return HealthObservation.Progressing($"deployment {revision}: {deployment.Phase}");
        }

        var why = $"deployment {revision} ended in {deployment.Phase}{(deployment.Cause is null ? "" : $" ({deployment.Cause})")}";

        // A deployment that fails never takes over: the one that served before keeps serving.
        var active = (await api.FindAppAsync(cfg.EffectiveAppName, ct))?.ActiveDeploymentId;
        return active is not null && active != revision
            ? HealthObservation.Reverted($"{why}; App Platform kept {active} live", active)
            : HealthObservation.Failed(why);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = DoTargetConfig.From(config);
        var api = Api(cfg);
        if (await api.FindAppAsync(cfg.EffectiveAppName, ct) is not { } app)
        {
            return null;
        }

        // Built on what serves, compared with what was last asked for: a change still rolling out
        // (or one that failed) is undone by deploying the serving spec with this component put back.
        var component = Names.Component(snapshot.ServiceName);
        var spec = await ServingSpecAsync(api, app, ct);
        if (!snapshot.Existed)
        {
            // A new component: take it out again. An app can't be left without a service or worker.
            RemoveComponent(spec, component);
            if (RunnableArrays.Sum(a => spec[a] is JsonArray items ? items.Count : 0) == 0)
            {
                await api.DeleteAppAsync(app.Id, ct);
                logger.LogInformation("Deleted App Platform app '{App}': {Service} was its only component.", app.Name, snapshot.ServiceName);
                return null;
            }
        }
        else
        {
            if (snapshot.Revision is null)
            {
                return null; // nothing served before: there is no earlier version to go back to
            }

            var previous = await api.GetDeploymentSpecAsync(app.Id, snapshot.Revision, ct)
                           ?? throw new InvalidOperationException(
                               $"App Platform no longer has deployment {snapshot.Revision}, so {snapshot.ServiceName} can't be put back.");
            Merge(spec, previous, component);
        }

        if (JsonNode.DeepEquals(Normalized(spec), Normalized(app.Spec)))
        {
            return app.PendingDeploymentId ?? app.ActiveDeploymentId; // already back, or on its way
        }

        var restored = await api.UpdateAppAsync(app.Id, spec, ct);
        logger.LogInformation(snapshot.Existed
            ? "Put {Service} in App Platform app '{App}' back as it was in the deployment that served before."
            : "Took {Service} out of App Platform app '{App}'.", snapshot.ServiceName, app.Name);
        return restored.PendingDeploymentId;
    }

    /// <summary>False: a deployment that fails never takes over, and <see cref="ObserveAsync"/> reports that.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    public Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = DoTargetConfig.From(config);
        return Task.FromResult(cfg.ReadToken(GetVariable) is null ? MissingToken(cfg) : null);
    }

    // ── Spec surgery ──────────────────────────────────────────────────────────

    /// <summary>
    /// The spec of the deployment that serves now. The app's own spec is the last one asked for,
    /// which still holds a change whose deployment failed; building on it would deploy that again.
    /// </summary>
    private static async Task<JsonObject> ServingSpecAsync(IDigitalOceanApi api, DoApp app, CancellationToken ct)
        => app.ActiveDeploymentId is { } active && await api.GetDeploymentSpecAsync(app.Id, active, ct) is { } spec
            ? spec
            : app.Spec.DeepClone().AsObject();

    /// <summary>The app's own settings from <paramref name="desired"/>, without any component.</summary>
    private static JsonObject Skeleton(JsonObject desired)
    {
        var spec = desired.DeepClone().AsObject();
        foreach (var array in ComponentArrays)
        {
            spec.Remove(array);
        }

        spec.Remove("ingress");
        return spec;
    }

    /// <summary>
    /// Makes <paramref name="component"/> and its routes in <paramref name="spec"/> what they are in
    /// <paramref name="source"/>; removes them when <paramref name="source"/> doesn't have the component.
    /// Returns false when that changed nothing.
    /// </summary>
    internal static bool Merge(JsonObject spec, JsonObject source, string component)
    {
        var before = spec.DeepClone();

        RemoveComponent(spec, component);
        if (FindComponent(source, component) is var (array, entry))
        {
            if (spec[array] is not JsonArray items)
            {
                spec[array] = items = [];
            }

            items.Add(entry.DeepClone());
            var rules = source["ingress"]?["rules"]?.AsArray()
                .Where(r => r?["component"]?["name"]?.GetValue<string>() == component)
                .Select(r => r!.DeepClone())
                .ToList() ?? [];
            if (rules.Count > 0)
            {
                if (spec["ingress"] is not JsonObject ingress)
                {
                    spec["ingress"] = ingress = [];
                }

                if (ingress["rules"] is not JsonArray existing)
                {
                    ingress["rules"] = existing = [];
                }

                foreach (var rule in rules)
                {
                    existing.Add(rule);
                }

                // Keep the routes in the order the source has them; routes it doesn't have stay first.
                var order = source["ingress"]!["rules"]!.AsArray().Select(r => r?.ToJsonString()).ToList();
                var sorted = existing.Select((r, i) => (Rule: r, Key: order.IndexOf(r?.ToJsonString()), Index: i))
                    .OrderBy(x => x.Key).ThenBy(x => x.Index).Select(x => x.Rule?.DeepClone()).ToList();
                ingress["rules"] = new JsonArray([.. sorted]);
            }
        }

        return !JsonNode.DeepEquals(Normalized(before), Normalized(spec));
    }

    private static (string Array, JsonObject Entry)? FindComponent(JsonObject spec, string component)
    {
        foreach (var array in ComponentArrays)
        {
            if (spec[array]?.AsArray().OfType<JsonObject>()
                    .FirstOrDefault(c => c["name"]?.GetValue<string>() == component) is { } entry)
            {
                return (array, entry);
            }
        }

        return null;
    }

    private static void RemoveComponent(JsonObject spec, string component)
    {
        foreach (var array in ComponentArrays)
        {
            if (spec[array] is JsonArray items)
            {
                foreach (var item in items.Where(c => c?["name"]?.GetValue<string>() == component).ToList())
                {
                    items.Remove(item);
                }

                if (items.Count == 0)
                {
                    spec.Remove(array);
                }
            }
        }

        if (spec["ingress"]?["rules"] is JsonArray rules)
        {
            foreach (var rule in rules.Where(r => r?["component"]?["name"]?.GetValue<string>() == component).ToList())
            {
                rules.Remove(rule);
            }
        }
    }

    /// <summary>
    /// The spec with components and routes in name order, so moving a component to the end of
    /// its list isn't a change.
    /// </summary>
    private static JsonNode Normalized(JsonNode spec)
    {
        var copy = spec.DeepClone().AsObject();
        foreach (var array in ComponentArrays)
        {
            if (copy[array] is JsonArray items)
            {
                copy[array] = new JsonArray([.. items.OrderBy(c => c?["name"]?.GetValue<string>(), StringComparer.Ordinal)
                    .Select(c => c?.DeepClone())]);
            }
        }

        if (copy["ingress"]?["rules"] is JsonArray rules)
        {
            copy["ingress"]!["rules"] = new JsonArray([.. rules.OrderBy(r => r?.ToJsonString(), StringComparer.Ordinal)
                .Select(r => r?.DeepClone())]);
        }

        return copy;
    }

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
