using System.Text.Json;

namespace Deployify.Core.Models;

/// <summary>
/// How many replicas the AppHost gives a resource with Aspire's <c>WithReplicas</c>. Aspire's manifest leaves the number
/// out; <c>AddDeployify()</c> writes it into its manifest entry (see <see cref="TargetSettings"/>).
/// </summary>
public static class ResourceReplicas
{
    /// <summary>The name of the replicas in the manifest entry's <c>settings</c>.</summary>
    public const string ManifestKey = "replicas";

    /// <summary>
    /// The AppHost's number of replicas, or null when it gives none. What an environment sets for the service, such as
    /// <see cref="ServiceOverride.Count"/>, goes before it; the target's default for every service comes after it.
    /// </summary>
    public static int? Read(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<int>(json)
            : null;
}
