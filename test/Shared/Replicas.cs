using Deployify.Core.Models;

namespace Deployify.Tests.Shared;

/// <summary>Gives a resource the number of replicas <c>AddDeployify()</c> writes into the manifest for <c>WithReplicas</c>.</summary>
internal static class Replicas
{
    public static AspireManifest WithReplicas(this AspireManifest manifest, string resource, int? replicas)
    {
        if (replicas is { } count)
        {
            (manifest.Resources[resource].Annotations ??= [])[TargetSettings.Annotation(ResourceReplicas.ManifestKey)] =
                count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return manifest;
    }

    /// <summary>Sets the environment's <c>serviceOverrides.{service}.count</c>, which goes before the AppHost's replicas.</summary>
    public static EnvironmentConfig WithCount(this EnvironmentConfig config, string service, int? count)
    {
        if (count is not null)
        {
            config.ServiceOverrides[service] = new ServiceOverride { Count = count };
        }

        return config;
    }
}
