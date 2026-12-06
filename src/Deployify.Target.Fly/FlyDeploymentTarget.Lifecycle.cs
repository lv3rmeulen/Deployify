using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Fly;

// destroy and apply --prune. What Deployify owns on Fly is the apps it created for this
// environment: their names start with the prefix and they carry the DEPLOYIFY_OWNER secret.
public sealed partial class FlyDeploymentTarget
{
    /// <summary>The apps this environment owns, by the resource names they were made from.</summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        return [.. (await OwnedAppsAsync(Api(cfg), cfg, ct))
            .Select(a => new ManagedService(FlyDiff.ResourceOf(a.Name, cfg.EffectivePrefix), a.Name, config.Name))];
    }

    /// <summary>Deletes the app, with its Machines, volumes, addresses and certificates.</summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var owned = await OwnedAppsAsync(api, cfg, ct);
        var match = owned.FirstOrDefault(a => a.Name == cfg.NameOf(service))
                    ?? owned.FirstOrDefault(a => FlyDiff.ResourceOf(a.Name, cfg.EffectivePrefix) == service);
        if (match is null)
        {
            return;
        }

        var volumes = await api.ListVolumesAsync(match.Name, ct);
        await api.DeleteAppAsync(match.Name, ct);
        logger.LogInformation("Deleted Fly app '{Name}'{Volumes}.", match.Name,
            volumes.Count == 0 ? "" : $" and its {volumes.Count} volume(s)");
    }

    /// <summary>With --volumes, deletes the environment's Managed Postgres clusters.</summary>
    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        if (!options.RemoveVolumes)
        {
            return [];
        }

        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var lines = new List<string>();
        foreach (var cluster in (await api.ListPostgresAsync(cfg.Org, ct)).Where(p => p.Name.StartsWith(cfg.EffectivePrefix, StringComparison.Ordinal)))
        {
            // Clusters carry no marker: one that an app of another environment uses (a longer
            // prefix that starts with this one) isn't this environment's to delete.
            var foreign = new List<string>();
            foreach (var app in cluster.AttachedApps)
            {
                var (found, _) = await api.FindAppAsync(app, ct);
                if (found is not null && !IsOwnedBy(await api.ListSecretsAsync(app, ct), cfg.Owner))
                {
                    foreign.Add(app);
                }
            }

            if (foreign.Count > 0)
            {
                logger.LogWarning("Kept Managed Postgres '{Name}': {Apps} use it, and they aren't this environment's.",
                    cluster.Name, string.Join(", ", foreign));
                continue;
            }

            await api.DeletePostgresAsync(cluster.Id, ct);
            lines.Add($"Managed Postgres '{cluster.Name}' and all its data");
        }

        return lines;
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var kept = new List<string>();
        if (!options.RemoveVolumes)
        {
            kept.Add($"Managed Postgres clusters named {cfg.EffectivePrefix}*, with their data (pass --volumes to delete them)");
        }

        kept.Add($"images in the container registry{(string.IsNullOrEmpty(config.ContainerRegistry) ? "" : $" {config.ContainerRegistry}")}");
        kept.Add("apps in the organization that Deployify didn't create for this environment");
        return Task.FromResult<IReadOnlyList<string>>(kept);
    }

    /// <summary>The organization's apps whose name starts with the prefix and that carry this environment's marker.</summary>
    private static async Task<List<FlyApp>> OwnedAppsAsync(IFlyApi api, FlyTargetConfig cfg, CancellationToken ct)
    {
        var owned = new List<FlyApp>();
        foreach (var app in (await api.ListAppsAsync(cfg.Org, ct)).Where(a => a.Name.StartsWith(cfg.EffectivePrefix, StringComparison.Ordinal)))
        {
            if (IsOwnedBy(await api.ListSecretsAsync(app.Name, ct), cfg.Owner))
            {
                owned.Add(app);
            }
        }

        return owned;
    }
}
