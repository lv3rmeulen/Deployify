using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Render;

// destroy and apply --prune. What Deployify owns on Render is what is in its project environment.
public sealed partial class RenderDeploymentTarget
{
    /// <summary>The services in the environment, by the resource names they were made from.</summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);
        if (await FindEnvironmentAsync(api, cfg, ownerId, ct) is not { } environment)
        {
            return [];
        }

        return
        [
            .. (await api.ListServicesAsync(ownerId, environment.Id, ct))
                .Select(s => new ManagedService(RenderDiff.ResourceOf(s.Name, cfg.EffectivePrefix), s.Id, config.Name))
        ];
    }

    /// <summary>Deletes the service (and its disk). Databases are only removed by destroy with --volumes.</summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);
        if (await FindEnvironmentAsync(api, cfg, ownerId, ct) is not { } environment)
        {
            return;
        }

        var services = await api.ListServicesAsync(ownerId, environment.Id, ct);
        var match = services.FirstOrDefault(s => s.Name == cfg.NameOf(service))
                    ?? services.FirstOrDefault(s => RenderDiff.ResourceOf(s.Name, cfg.EffectivePrefix) == service);
        if (match is null)
        {
            return;
        }

        await api.DeleteServiceAsync(match.Id, ct);
        logger.LogInformation("Deleted Render service '{Name}'{Disk}.", match.Name, match.Disk is null ? "" : " and its disk");
    }

    /// <summary>With --volumes, deletes the Postgres databases and Key Value instances in the environment.</summary>
    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        if (!options.RemoveVolumes)
        {
            return [];
        }

        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);
        if (await FindEnvironmentAsync(api, cfg, ownerId, ct) is not { } environment)
        {
            return [];
        }

        var lines = new List<string>();
        foreach (var id in environment.PostgresIds)
        {
            var db = await api.GetPostgresAsync(id, ct);
            await api.DeletePostgresAsync(id, ct);
            lines.Add($"Render Postgres '{db?.Name ?? id}' and all its data");
        }

        foreach (var id in environment.KeyValueIds)
        {
            var kv = await api.GetKeyValueAsync(id, ct);
            await api.DeleteKeyValueAsync(id, ct);
            lines.Add($"Render Key Value '{kv?.Name ?? id}' and its data");
        }

        return lines;
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var kept = new List<string>();
        if (!options.RemoveVolumes)
        {
            kept.Add($"Render Postgres and Key Value in {cfg.Project}/{cfg.EffectiveEnvironment}, with their data (pass --volumes to delete them)");
        }

        kept.Add($"the Render project '{cfg.Project}' and its environment '{cfg.EffectiveEnvironment}'");
        kept.Add($"images in the container registry{(string.IsNullOrEmpty(config.ContainerRegistry) ? "" : $" {config.ContainerRegistry}")}");
        if (!string.IsNullOrEmpty(cfg.RegistryCredentialsVariable))
        {
            kept.Add($"the registry credential '{cfg.EffectivePrefix}registry'");
        }

        return Task.FromResult<IReadOnlyList<string>>(kept);
    }
}
