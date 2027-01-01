using System;
using System.Collections.Generic;
using System.Linq;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Deployify.Target.AzureContainerApps;

namespace Deployify.Hosting;

/// <summary>A callback from <c>WithDeployifyContainerApp</c>.</summary>
internal sealed record DeployifyContainerAppAnnotation(Action<AcaServiceSettings> Configure) : IResourceAnnotation;

/// <summary>
/// Writes the settings the AppHost gives its resources for a target into the Deployify resource's manifest entry,
/// so they also reach Deployify's own CLI, which only sees the manifest.
/// </summary>
internal static class DeployifyTargetSettings
{
    public static void Write(ManifestPublishingContext context, IEnumerable<IResource> resources)
    {
        var containerApps = resources
            .Select(r => (r.Name, Callbacks: r.Annotations.OfType<DeployifyContainerAppAnnotation>().ToList()))
            .Where(r => r.Callbacks.Count > 0)
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .ToList();
        if (containerApps.Count == 0)
        {
            return;
        }

        var writer = context.Writer;
        writer.WriteStartObject("settings");
        writer.WriteStartObject(AcaServiceSettings.ManifestKey);
        foreach (var (name, callbacks) in containerApps)
        {
            var settings = new AcaServiceSettings();
            foreach (var callback in callbacks)
            {
                callback.Configure(settings);
            }

            writer.WritePropertyName(name);
            settings.ToManifest().WriteTo(writer);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }
}
