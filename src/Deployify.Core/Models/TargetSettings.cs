using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Jobs;

namespace Deployify.Core.Models;

/// <summary>
/// Settings the AppHost gives a resource for one deployment target, or for all of them (<see cref="ResourceProbe"/>, <see cref="ResourceReplicas"/>). <c>AddDeployify()</c> writes them into its
/// manifest entry (<c>"settings": { "{target}": { "{resource}": { … } } }</c>), and loading the manifest puts each
/// on its resource as an annotation, which a manifest read back from state still has.
/// </summary>
public static class TargetSettings
{
    private const string Prefix = "deployify.io/settings/";

    /// <summary>The annotation that holds a resource's settings for <paramref name="target"/>, as JSON.</summary>
    public static string Annotation(string target) => Prefix + target;

    /// <summary>The resource's settings for every target, as JSON texts.</summary>
    internal static IEnumerable<string> All(AspireResource resource)
        => resource.Annotations?.Where(a => a.Key.StartsWith(Prefix, StringComparison.Ordinal)).Select(a => a.Value) ?? [];

    /// <summary>
    /// Moves the settings in <c>deployify.v0</c> resources onto the resources they are for. Run before
    /// <see cref="AspireManifestExtensions.WithInferredReferences"/>, which looks for references in them, and
    /// before <see cref="AspireManifestJobExtensions.WithJobs"/>, which removes the <c>deployify.v0</c> resources.
    /// </summary>
    public static AspireManifest WithTargetSettings(this AspireManifest manifest)
    {
        var resources = new Dictionary<string, AspireResource>(manifest.Resources);
        foreach (var entry in manifest.Resources.Values.Where(r => r.Type == JobAnnotations.WaitsResourceType))
        {
            if (entry.ExtensionData is null || !entry.ExtensionData.TryGetValue("settings", out var settings) ||
                settings.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var target in settings.EnumerateObject().Where(t => t.Value.ValueKind == JsonValueKind.Object))
            {
                foreach (var setting in target.Value.EnumerateObject().Where(s => resources.ContainsKey(s.Name)))
                {
                    var copy = resources[setting.Name].Copy();
                    copy.Annotations ??= [];
                    copy.Annotations[Annotation(target.Name)] = setting.Value.GetRawText();
                    resources[setting.Name] = copy;
                }
            }
        }

        return new AspireManifest { Resources = resources, ExtensionData = manifest.ExtensionData };
    }
}
