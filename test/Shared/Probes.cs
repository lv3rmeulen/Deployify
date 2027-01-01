using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Tests.Shared;

/// <summary>Gives a resource the health probes <c>AddDeployify()</c> writes into the manifest for <c>WithHttpProbe</c>.</summary>
internal static class Probes
{
    public static ResourceProbe Startup(string path = "/started", string endpoint = "http")
        => new(ResourceProbe.Startup, endpoint, path) { PeriodSeconds = 5, TimeoutSeconds = 1, FailureThreshold = 20, SuccessThreshold = 1 };

    public static ResourceProbe Readiness(string path = "/health", string endpoint = "http")
        => new(ResourceProbe.Readiness, endpoint, path) { PeriodSeconds = 5, TimeoutSeconds = 1, FailureThreshold = 4, SuccessThreshold = 2 };

    public static ResourceProbe Liveness(string path = "/alive", string endpoint = "http")
        => new(ResourceProbe.Liveness, endpoint, path) { PeriodSeconds = 20, TimeoutSeconds = 3, FailureThreshold = 6, SuccessThreshold = 1 };

    public static AspireManifest WithProbes(this AspireManifest manifest, string resource, params ResourceProbe[] probes)
    {
        (manifest.Resources[resource].Annotations ??= [])[TargetSettings.Annotation(ResourceProbe.ManifestKey)] =
            JsonSerializer.Serialize(probes, ResourceProbe.JsonOptions);
        return manifest;
    }
}
