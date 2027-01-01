using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Deployify.ControlPlane.State;
using Deployify.Core.State;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>Two environments of different applications that keep their state in the same place.</summary>
public sealed record StateConflict(string FirstApplication, string FirstEnvironment, string SecondApplication, string SecondEnvironment, string Location)
{
    public bool Involves(string application)
        => string.Equals(FirstApplication, application, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(SecondApplication, application, StringComparison.OrdinalIgnoreCase);

    public override string ToString()
        => $"{FirstApplication} ({FirstEnvironment}) and {SecondApplication} ({SecondEnvironment}) keep their state in the same place, {Location}. " +
           "They would share a lock, an inventory and a release history, and could delete each other's services. " +
           "Give each application its own State.Prefix in deployify-state.json.";
}

/// <summary>
/// Finds applications that would overwrite each other's deployment state. <c>State.Prefix</c> has the
/// same default everywhere, so two applications in one bucket that both have a prod collide unless
/// one of them sets it.
/// </summary>
public static class StateLocations
{
    public static IReadOnlyList<StateConflict> FindConflicts(
        IEnumerable<(string Application, string Directory, IReadOnlyList<CatalogEnvironment> Environments)> applications)
    {
        var seen = new Dictionary<string, (string Application, string Environment)>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<StateConflict>();
        foreach (var (application, directory, environments) in applications)
        {
            foreach (var environment in environments)
            {
                var location = Of(environment, directory);
                if (!seen.TryGetValue(location, out var other))
                {
                    seen[location] = (application, environment.Name);
                }
                else if (!string.Equals(other.Application, application, StringComparison.OrdinalIgnoreCase))
                {
                    conflicts.Add(new StateConflict(other.Application, other.Environment, application, environment.Name, location));
                }
            }
        }

        return conflicts;
    }

    /// <summary>Where an environment's state is: the backend, then the prefix and the environment.</summary>
    /// <remarks>
    /// Not <see cref="IStateBackend.Description"/>: that is for people, and leaves out the cluster or
    /// endpoint that tells two backends apart.
    /// </remarks>
    internal static string Of(CatalogEnvironment environment, string directory)
    {
        var config = environment.Config.State ?? new StateBackendConfig();
        var backend = config.Backend switch
        {
            StateBackendType.S3 => $"s3://{config.S3?.Bucket}",
            StateBackendType.AzureBlob => $"{Endpoint(config.AzureBlob?.Endpoint) ?? $"https://{config.AzureBlob?.AccountName}.blob.core.windows.net"}/{config.AzureBlob?.Container}",
            StateBackendType.Gcs => $"{Endpoint(config.Gcs?.Endpoint)}gs://{config.Gcs?.Bucket}",
            StateBackendType.Consul => $"consul {Endpoint((config.Consul ?? new ConsulStateConfig()).Address)}",
            StateBackendType.Kubernetes => $"kubernetes {config.Kubernetes?.KubeConfigPath} {config.Kubernetes?.Context} {(config.Kubernetes ?? new KubernetesStateConfig()).Namespace}",
            _ => Path.GetFullPath(directory)
        };
        var prefix = string.IsNullOrWhiteSpace(config.Prefix) ? "" : config.Prefix.Trim('/') + "/";
        return $"{backend}/{prefix}{environment.Name}";
    }

    private static string? Endpoint(string? address) => string.IsNullOrWhiteSpace(address) ? null : address.Trim().TrimEnd('/');
}
