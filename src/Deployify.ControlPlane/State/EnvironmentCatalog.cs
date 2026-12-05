using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.Core.Models;
using Deployify.Core.Services;
using Deployify.Core.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.State;

/// <summary>One deployable environment of <c>deployify-state.json</c>, with the control plane's rules for it.</summary>
public sealed record CatalogEnvironment(string Name, EnvironmentConfig Config, EnvironmentPolicy Policy, int Order)
{
    public string Target => Config.Target.Value;
}

/// <summary>
/// The environments of <c>deployify-state.json</c> in <see cref="ControlPlaneOptions.WorkingDirectory"/>,
/// re-read when the file changes, and their deployment state.
/// </summary>
public sealed class EnvironmentCatalog(IOptions<ControlPlaneOptions> options, ILogger<EnvironmentCatalog> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<CatalogEnvironment> _environments = [];
    private DateTime _loadedWriteTime = DateTime.MinValue;

    public string Directory => Path.GetFullPath(options.Value.WorkingDirectory);

    /// <summary>Deployable environments (not abstract ones), in promotion order, then by name.</summary>
    public async Task<IReadOnlyList<CatalogEnvironment>> GetAsync(CancellationToken ct = default)
    {
        var path = Path.Combine(Directory, StateManager.StateFileName);
        var writeTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        if (writeTime == _loadedWriteTime && _environments.Count > 0)
        {
            return _environments;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (writeTime != _loadedWriteTime || _environments.Count == 0)
            {
                var file = await new StateManager().LoadFileAsync(Directory, ct);
                _environments = Order(file, options.Value);
                _loadedWriteTime = writeTime;
                logger.LogInformation("Loaded {Count} environments from {Path}", _environments.Count, path);
            }

            return _environments;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<CatalogEnvironment?> FindAsync(string name, CancellationToken ct = default)
        => (await GetAsync(ct)).FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Opens the environment's deployment state, read-only by convention: the CLI is what changes it.</summary>
    public StateSession Open(CatalogEnvironment environment)
        => new(Directory, environment.Name, environment.Config.State);

    /// <summary>
    /// Environments in promotion order: each after the one it is promoted from
    /// (<see cref="EnvironmentPolicy.PromoteFrom"/>), unrelated ones by name.
    /// </summary>
    internal static IReadOnlyList<CatalogEnvironment> Order(DeployifyStateFile file, ControlPlaneOptions options)
    {
        var deployable = file.Environments
            .Where(e => !e.Value.Abstract)
            .ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase);

        int Depth(string name, int guard = 0)
        {
            var from = options.Policy(name).PromoteFrom;
            return from is null || guard > deployable.Count || !deployable.ContainsKey(from) ? 0 : Depth(from, guard + 1) + 1;
        }

        return [.. deployable
            .Select(e =>
            {
                e.Value.Name = e.Key;
                return (e.Key, e.Value, Depth: Depth(e.Key));
            })
            .OrderBy(e => e.Depth)
            .ThenBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .Select((e, i) => new CatalogEnvironment(e.Key, e.Value, options.Policy(e.Key), i))];
    }
}
