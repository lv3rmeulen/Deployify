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
/// <c>deployify destroy</c> and <c>apply --prune</c>. What Deployify may delete is what its IaC
/// partial owns. Databases, buckets and volumes hold data: they go only with <c>--volumes</c>.
/// </summary>
public sealed partial class RailwayDeploymentTarget : IResourceLifecycle
{
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        if (scope.EnvironmentId is null)
        {
            return [];
        }

        var live = await LoadLiveAsync(api, scope, ct);
        return
        [
            .. Owned(live, cfg)
                .Where(o => o.Type is "service" or "database" or "bucket")
                .Select(o => new ManagedService(o.Name, Id, config.Name))
        ];
    }

    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        if (scope.EnvironmentId is null)
        {
            return;
        }

        var live = await LoadLiveAsync(api, scope, ct);
        var owned = Owned(live, cfg).FirstOrDefault(o => o.Name == service && o.Type is "service" or "database" or "bucket");
        if (owned.Name is null)
        {
            return; // already gone, or never Deployify's
        }

        if (owned.Type is "database" or "bucket" && !options.RemoveVolumes)
        {
            logger.LogWarning("Kept {Type} {Name} and its data: pass --volumes to delete it.",
                owned.Type == "database" ? "Railway database" : "bucket", service);
            return;
        }

        if (await api.GetStagedPatchAsync(scope.EnvironmentId, ct) is not null)
        {
            throw new InvalidOperationException(
                $"Railway environment '{scope.EnvironmentName}' has staged changes that aren't deployed yet. Deploy or discard them first.");
        }

        if (owned.Type == "bucket")
        {
            await api.DeleteBucketAsync(scope.EnvironmentId, live.BucketId(service)!, ct);
            logger.LogInformation("Deleted bucket {Bucket} and every object in it.", service);
            return;
        }

        var volumes = live.MountedVolumeIds(live.Service(service)!);
        var address = owned.Address;
        var changeSet = new JsonObject
        {
            ["version"] = ChangeSetBuilder.Version,
            ["changes"] = new JsonArray(new JsonObject
            {
                ["kind"] = "resource.delete",
                ["address"] = address,
                ["previous"] = new JsonObject { ["address"] = address, ["type"] = owned.Type, ["name"] = service },
                ["path"] = $"resources.{address}",
                ["summary"] = $"Delete {owned.Type} {service}",
                ["severity"] = "destructive",
                ["deployEffect"] = "deploy"
            }),
            ["partial"] = cfg.Partial,
            ["declared"] = new JsonArray([.. Owned(live, cfg).Where(o => o.Address != address).Select(o => (JsonNode)o.Address)])
        };
        await ApplyChangeSetAsync(api, scope.EnvironmentId, changeSet, live.Snapshot.ConfigEtag, cfg, ct);

        if (options.RemoveVolumes)
        {
            foreach (var volume in volumes)
            {
                await api.DeleteVolumeAsync(volume, ct);
                logger.LogInformation("Deleted the volume of {Service} and its data.", service);
            }
        }
    }

    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        var lines = new List<string>();
        if (scope.EnvironmentId is null || !options.RemoveVolumes)
        {
            return lines;
        }

        // A PR environment Deployify created goes as a whole, with whatever is left in it.
        if (cfg.CreateEnvironment && scope.IsEphemeral)
        {
            await api.DeleteEnvironmentAsync(scope.EnvironmentId, ct);
            ForgetScope(cfg);
            lines.Add($"Railway environment '{scope.EnvironmentName}' (ephemeral, created by Deployify)");
            return lines;
        }

        // Volumes whose service is gone.
        var live = await LoadLiveAsync(api, scope, ct);
        foreach (var volume in Owned(live, cfg).Where(o => o.Type == "volume"))
        {
            if (live.VolumeId(volume.Name) is { } id)
            {
                await api.DeleteVolumeAsync(id, ct);
                lines.Add($"volume {volume.Name} and its data");
            }
        }

        return lines;
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var kept = new List<string>();
        if (!options.RemoveVolumes)
        {
            kept.Add("Railway databases, buckets and volumes, with their data (pass --volumes to delete the ones Deployify created)");
        }

        if (!(cfg.CreateEnvironment && options.RemoveVolumes))
        {
            kept.Add($"the Railway environment '{cfg.EffectiveEnvironment}' itself");
        }

        kept.Add("resources in the environment that Deployify's partial doesn't own");
        kept.Add($"images in the container registry{(string.IsNullOrEmpty(config.ContainerRegistry) ? "" : $" {config.ContainerRegistry}")}");
        return Task.FromResult<IReadOnlyList<string>>(kept);
    }

    /// <summary>The resources Deployify's partial owns that still exist, by address.</summary>
    private static IEnumerable<(string Address, string Type, string Name)> Owned(LiveEnvironment live, RailwayTargetConfig cfg)
    {
        foreach (var (address, owner) in live.Snapshot.Partials ?? throw MissingOwnership())
        {
            var dot = address.IndexOf('.');
            if (owner != cfg.Partial || dot <= 0)
            {
                continue;
            }

            var (type, name) = (address[..dot], address[(dot + 1)..]);
            if (live.Id(type, name) is not null)
            {
                yield return (address, type, name);
            }
        }
    }

    private static InvalidOperationException MissingOwnership() => new(
        "Railway didn't report which IaC partial owns each resource (environment.iacPartials), so Deployify can't tell what it may delete.");

    private static async Task<LiveEnvironment> LoadLiveAsync(IRailwayApi api, RailwayTargetScope scope, CancellationToken ct)
    {
        var snapshot = await api.GetEnvironmentAsync(scope.EnvironmentId!, ct);
        if (snapshot.Partials is null)
        {
            throw MissingOwnership();
        }

        return new LiveEnvironment(snapshot,
            await api.ListServicesAsync(scope.ProjectId, ct),
            await api.ListVolumesAsync(scope.ProjectId, ct),
            await api.ListBucketsAsync(scope.ProjectId, ct));
    }
}
