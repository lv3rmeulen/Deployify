using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The Dapr components of <c>dapr.componentsPath</c>, which belong to the Container Apps environment: made
/// ready before the first Dapr app is deployed, since a sidecar reads them when it starts.
/// </summary>
public sealed partial class AcaDeploymentTarget
{
    /// <summary>Environments whose components this process has made ready, and whether that changed any.</summary>
    private readonly ConcurrentDictionary<string, Lazy<Task<bool>>> _daprComponents = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Apps already looked at for a restart after a component changed.</summary>
    private readonly ConcurrentDictionary<string, bool> _daprRestarts = new(StringComparer.OrdinalIgnoreCase);

    private static string DaprKey(AcaTargetConfig cfg)
        => $"{cfg.SubscriptionId}/{cfg.ResourceGroup}/{cfg.EnvironmentName}/{cfg.DeployifyEnvironment}/{cfg.AppPrefix}";

    /// <summary>The components to deploy. Throws when one can't be deployed, which stops plan and generate.</summary>
    private IReadOnlyList<AcaDaprComponent> LoadDaprComponents(IEnumerable<AcaApp> apps, EnvironmentConfig config, AcaTargetConfig cfg)
        => AcaDaprComponents.Load(config, cfg, apps.FirstOrDefault(a => a.DaprEnabled)?.DaprAppIds ?? [],
            message => logger.LogWarning("{Message}", message));

    /// <summary>Stops plan and generate when Container Apps can't run an app's sidecar as the AppHost has it.</summary>
    private static void CheckDapr(IEnumerable<AcaApp> apps)
    {
        if (apps.FirstOrDefault(a => a.DaprProblem is not null) is { } app)
        {
            throw new InvalidOperationException(app.DaprProblem);
        }
    }

    /// <summary>
    /// Before a Dapr app is deployed: creates or updates the environment's components, once per process. Returns
    /// true when that changed any.
    /// </summary>
    private async Task<bool> EnsureDaprComponentsAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        if (!app.DaprEnabled || string.IsNullOrWhiteSpace(config.Dapr.ComponentsPath))
        {
            return false;
        }

        var key = DaprKey(cfg);
        var ensure = _daprComponents.GetOrAdd(key, _ => new Lazy<Task<bool>>(() => DeployDaprComponentsAsync(app, config, cfg, client, ct)));
        try
        {
            return await ensure.Value;
        }
        catch
        {
            _daprComponents.TryRemove(new KeyValuePair<string, Lazy<Task<bool>>>(key, ensure));
            throw;
        }
    }

    private async Task<bool> DeployDaprComponentsAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        var components = LoadDaprComponents([app], config, cfg);
        if (components.Count == 0)
        {
            return false;
        }

        // All decided before anything changes, so a component that can't be deployed stops the others too.
        var live = (await client.ListDaprComponentsAsync(ct)).ToDictionary(c => c.Name, StringComparer.Ordinal);
        var deploy = new List<(AcaDaprComponent Component, bool Exists)>();
        foreach (var component in components)
        {
            if (!live.TryGetValue(component.Name, out var existing))
            {
                deploy.Add((component, false));
                continue;
            }

            if (AcaDaprComponents.Merge(component, existing, cfg, app.DaprAppIds, out var others) is not { } merged)
            {
                continue;
            }

            if (others.Count > 0)
            {
                logger.LogWarning("Updating Dapr component {Component} also changes it for apps outside this environment: {Others}.",
                    component.Name, others is ["*"] ? "every app in the Container Apps environment" : string.Join(", ", others));
            }

            deploy.Add((merged, true));
        }

        foreach (var (component, exists) in deploy)
        {
            await client.SetDaprComponentAsync(component, ct);
            logger.LogInformation("{Action} Dapr component {Component} ({Type}).", exists ? "Updated" : "Created", component.Name, component.Type);
        }

        return deploy.Count > 0;
    }

    /// <summary>
    /// The revision an existing app runs before its deploy, when its components just changed and it may need a
    /// restart (<see cref="RestartForDaprAsync"/>); otherwise null.
    /// </summary>
    private async Task<string?> RevisionBeforeDaprChangeAsync(
        AcaApp app, bool componentsChanged, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
        => componentsChanged && _daprRestarts.TryAdd($"{DaprKey(cfg)}/{app.Name}", true)
            ? (await client.GetAppAsync(app.Name, ct))?.LatestRevision
            : null;

    /// <summary>
    /// A sidecar may only read its components when it starts: when the deploy made no new revision, the
    /// running one is restarted. A failure is only a warning.
    /// </summary>
    private async Task RestartForDaprAsync(AcaApp app, string? before, AcaCliClient client, CancellationToken ct)
    {
        if (before is null)
        {
            return;
        }

        string? problem;
        try
        {
            problem = (await client.GetAppAsync(app.Name, ct))?.LatestRevision == before
                ? await client.RestartRevisionAsync(app.Name, before, ct)
                : null;
        }
        catch (InvalidOperationException ex)
        {
            problem = ex.Message;
        }

        if (problem is not null)
        {
            logger.LogWarning("Dapr components of {Name} changed but revision {Revision} could not be restarted: {Reason}", app.Name, before, problem);
        }
    }

    /// <summary>Writes each component to <c>{component}.daprcomponent.json</c>, as <c>dapr-component set --yaml</c> reads it.</summary>
    private static async Task<IReadOnlyList<string>> WriteDaprComponentsAsync(
        IReadOnlyList<AcaDaprComponent> components, string outputDirectory, CancellationToken ct)
    {
        var paths = new List<string>();
        foreach (var component in components)
        {
            Directory.CreateDirectory(outputDirectory);
            var path = Path.Combine(outputDirectory, $"{component.Name}.daprcomponent.json");
            await File.WriteAllTextAsync(path, component.ToJson(), new System.Text.UTF8Encoding(false), ct);
            paths.Add(path);
        }

        return paths;
    }
}
