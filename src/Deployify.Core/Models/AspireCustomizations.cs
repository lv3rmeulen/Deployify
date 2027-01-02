using System.Collections.Generic;
using System.Text.Json;

namespace Deployify.Core.Models;

/// <summary>
/// Customizations the AppHost gives a resource for one of Aspire's own publishers, such as
/// <c>PublishAsKubernetesService</c>. They are callbacks on Aspire's objects, which Deployify doesn't generate, so it
/// can't apply them. <c>AddDeployify()</c> writes their names into its manifest entry (see <see cref="TargetSettings"/>),
/// so a target can say that it leaves them out.
/// </summary>
public static class AspireCustomizations
{
    /// <summary>The name of the customizations in the manifest entry's <c>settings</c>.</summary>
    public const string ManifestKey = "aspireCustomizations";

    /// <summary>The method of <c>Aspire.Hosting.Kubernetes</c> that customizes a service's Kubernetes objects.</summary>
    public const string Kubernetes = "PublishAsKubernetesService";

    /// <summary>The method of <c>Aspire.Hosting.Docker</c> that customizes a service in Aspire's compose file.</summary>
    public const string Compose = "PublishAsDockerComposeService";

    /// <summary>Whether the AppHost customizes the resource with <paramref name="method"/>.</summary>
    public static bool Has(AspireResource resource, string method)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json) &&
           (JsonSerializer.Deserialize<List<string>>(json) ?? []).Contains(method);
}
