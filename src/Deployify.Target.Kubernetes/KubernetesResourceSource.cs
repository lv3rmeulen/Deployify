using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.ResourceSources;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// The resources Deployify deployed to a Kubernetes cluster, for the Aspire dashboard: every
/// service's Deployment with its pods, read through kubectl (with the environment's kubeconfig
/// and context). Logs come from <c>kubectl logs</c>; start/stop scale the Deployment, restart
/// rolls it (or deletes one pod).
/// </summary>
public sealed class KubernetesResourceSource : PollingResourceSource
{
    private readonly KubernetesTargetConfig _config;
    private readonly KubectlRunner _kubectl;
    private readonly string _platform;
    private readonly string? _objectSelector;
    private IReadOnlyDictionary<string, KubernetesResourceLocation> _locations =
        new Dictionary<string, KubernetesResourceLocation>(StringComparer.Ordinal);

    /// <param name="platform">What <see cref="DisplayName"/> calls the cluster's deployments: Kubernetes, or Helm.</param>
    /// <param name="objectSelector">
    /// The label selector for the objects, in place of Deployify's own label: the Helm target's objects
    /// carry Helm's (<see cref="KubectlRunner.ManagedByDeployifyOrHelmSelector"/>).
    /// </param>
    internal KubernetesResourceSource(
        KubernetesTargetConfig config, KubectlRunner kubectl, ResourceSourceOptions options, ILogger logger,
        string platform = "Kubernetes", string? objectSelector = null)
        : base(options, logger)
    {
        _config = config;
        _kubectl = kubectl;
        _platform = platform;
        _objectSelector = objectSelector;
    }

    public override string DisplayName
        => $"{_platform} ({_config.Context ?? "current context"}, {(_config.SharedNamespace ? $"namespace {_config.Namespace!.Trim()}" : $"{_config.NamespacePrefix}-*")})";

    protected override async Task<IReadOnlyList<ResourceSnapshot>> GetResourcesAsync(CancellationToken ct)
    {
        // A shared namespace that is another environment's holds nothing of this one's.
        if (_config.SharedNamespace &&
            await KubernetesSharedNamespace.OwnerAsync(_kubectl, _config.Namespace!.Trim(), ct) != KubernetesSharedNamespace.EnvironmentOf(_config))
        {
            return [];
        }

        var managed = await _kubectl.GetManagedObjectsJsonAsync(ct, _objectSelector);
        var pods = await _kubectl.GetManagedPodsJsonAsync(ct);
        var (resources, locations) = KubernetesResourceMapper.Map(managed, pods, _config, Options);
        _locations = locations;
        return resources;
    }

    public override async IAsyncEnumerable<ResourceLogLine> WatchLogsAsync(
        string resourceName, bool follow, [EnumeratorCancellation] CancellationToken ct)
    {
        var location = Locate(resourceName);
        await foreach (var line in _kubectl.StreamLogsAsync(
                           location.Namespace, location.Pod, location.Pod is null ? location.PodSelector : null,
                           follow, Options.LogTailLines, ct))
        {
            yield return new ResourceLogLine(KubernetesLogs.TimestampFirst(line.Text), line.IsStdErr);
        }
    }

    public override async Task<ResourceCommandResult> ExecuteCommandAsync(string resourceName, string commandName, CancellationToken ct)
    {
        var location = Locate(resourceName);
        try
        {
            if (location.Pod is { } pod)
            {
                if (commandName != ResourceCommandNames.Restart)
                {
                    return ResourceCommandResult.Failed($"Pods have no '{commandName}' command.");
                }

                await _kubectl.DeleteAsync("pod", location.Namespace, pod, ct);
                return ResourceCommandResult.Succeeded($"Deleted pod {pod}.");
            }

            var ns = location.Namespace;
            var service = location.Service;
            switch (commandName)
            {
                case ResourceCommandNames.Restart:
                    if (!await _kubectl.RolloutRestartAsync(service, ns, ct))
                    {
                        return ResourceCommandResult.Failed($"kubectl rollout restart of {ns}/{service} failed.");
                    }

                    return ResourceCommandResult.Succeeded($"Restarting {service}.");

                case ResourceCommandNames.Stop:
                    if (location.DesiredReplicas == 0)
                    {
                        return ResourceCommandResult.Succeeded($"{service} is already stopped.");
                    }

                    // Remember the count first, so start can put it back even if scaling fails halfway.
                    await _kubectl.AnnotateAsync("deployment", service, ns, KubernetesResourceMapper.StoppedReplicasAnnotation,
                        location.DesiredReplicas.ToString(CultureInfo.InvariantCulture), ct);
                    await _kubectl.ScaleDeploymentAsync(service, ns, 0, ct);
                    return ResourceCommandResult.Succeeded($"Scaled {service} to 0 (was {location.DesiredReplicas}).");

                case ResourceCommandNames.Start:
                    var replicas = location.StoppedReplicas is > 0 ? location.StoppedReplicas.Value : Math.Max(1, _config.DefaultReplicas);
                    await _kubectl.ScaleDeploymentAsync(service, ns, replicas, ct);
                    await _kubectl.AnnotateAsync("deployment", service, ns, KubernetesResourceMapper.StoppedReplicasAnnotation, null, ct);
                    return ResourceCommandResult.Succeeded($"Scaled {service} to {replicas}.");

                default:
                    return ResourceCommandResult.Failed($"Unknown command '{commandName}'.");
            }
        }
        catch (InvalidOperationException ex)
        {
            return ResourceCommandResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Where a resource is. Before the first poll (or for a name it hasn't seen) the name is
    /// taken to be a service, which lives in its own namespace.
    /// </summary>
    private KubernetesResourceLocation Locate(string resourceName)
        => _locations.TryGetValue(resourceName, out var location)
            ? location
            : new KubernetesResourceLocation(
                KubernetesManifestGenerator.NamespaceFor(_config, resourceName), resourceName, null,
                _config.DefaultReplicas, null, $"app={resourceName}");
}
