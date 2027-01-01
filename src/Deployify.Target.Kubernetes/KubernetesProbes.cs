using System;
using System.Collections.Generic;
using Deployify.Core.Models;

namespace Deployify.Target.Kubernetes;

/// <summary>An HTTP probe of the AppHost (<c>WithHttpProbe</c>), on one of the service's ports.</summary>
/// <param name="Port">The name of the container port.</param>
/// <param name="Https">The container itself speaks HTTPS on the port. Kubernetes doesn't check the certificate.</param>
public sealed record KubernetesProbe(ResourceProbe Settings, string Port, bool Https)
{
    public string Path => Settings.RootedPath();

    public override string ToString() => $"{Settings.Type} {Path} on {Port}";
}

/// <summary>Turns the AppHost's probes into those of a pod.</summary>
internal static class KubernetesProbes
{
    /// <param name="ports">The service's ports, by the name of their endpoint in the AppHost.</param>
    public static List<KubernetesProbe> For(string service, AspireResource resource, IReadOnlyDictionary<string, KubernetesPort> ports)
    {
        var probes = new List<KubernetesProbe>();
        foreach (var probe in ResourceProbe.Read(resource))
        {
            if (probe.EndpointOf(resource) is not { } endpoint)
            {
                throw new InvalidOperationException(
                    $"The {probe.Type} probe of '{service}' calls its endpoint '{probe.Endpoint}', which isn't in the manifest.");
            }

            if (probe.Type != ResourceProbe.Readiness && probe.SuccessThreshold > 1)
            {
                throw new InvalidOperationException(
                    $"The {probe.Type} probe of '{service}' has successThreshold {probe.SuccessThreshold}, and Kubernetes only " +
                    "allows 1 there. Only a readiness probe can ask for more.");
            }

            probes.Add(new KubernetesProbe(probe, ports[endpoint.Name].Name, endpoint.Https));
        }

        return probes;
    }
}
