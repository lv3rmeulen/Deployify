using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Jobs;
using Deployify.Core.Models;

namespace Deployify.Target.Compose;

/// <summary>
/// The order services start in, for <c>depends_on</c>: after the services they wait for (<c>WaitFor</c>), and after
/// the ones they refer to. Compose refuses a file whose services depend on each other in a circle, so what would
/// close one is left out. Waits go first: a reference only needs the other service's name, which doesn't change.
/// </summary>
internal static class ComposeDependencies
{
    /// <param name="manifest">The manifest, with references and jobs applied.</param>
    /// <param name="onSkippedWait">Called with a service and the one it waits for, when the waits themselves form a circle.</param>
    /// <returns>For each service, the services that start before it, sorted by name.</returns>
    public static IReadOnlyDictionary<string, List<string>> Order(AspireManifest manifest, Action<string, string>? onSkippedWait = null)
    {
        var services = manifest.Resources.Where(r => r.Value.IsDeployable).ToList();
        var edges = services.ToDictionary(s => s.Key, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

        foreach (var (name, resource) in services)
        {
            foreach (var dependency in Waits(manifest, resource).Where(d => d != name))
            {
                if (!TryAdd(edges, name, dependency))
                {
                    onSkippedWait?.Invoke(name, dependency);
                }
            }
        }

        foreach (var (name, resource) in services)
        {
            foreach (var dependency in References(resource).Where(d => d != name && edges.ContainsKey(d)))
            {
                TryAdd(edges, name, dependency);
            }
        }

        return edges.ToDictionary(e => e.Key, e => e.Value.ToList(), StringComparer.Ordinal);
    }

    /// <summary>Every service <paramref name="name"/> refers to or waits for, also those <see cref="Order"/> leaves out.</summary>
    public static List<string> All(AspireManifest manifest, string name)
        => [.. References(manifest.Resources[name]).Concat(Waits(manifest, manifest.Resources[name]))
            .Where(d => d != name && manifest.Resources.TryGetValue(d, out var r) && r.IsDeployable)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];

    private static IEnumerable<string> References(AspireResource resource) => resource.References?.Select(r => r.Name) ?? [];

    private static IEnumerable<string> Waits(AspireManifest manifest, AspireResource resource)
        => JobAnnotations.Names(resource, JobAnnotations.WaitsFor).Select(w => Service(manifest, w)).OfType<string>().Distinct(StringComparer.Ordinal);

    /// <summary>The service that runs the resource: a wait for a database is a wait for its server. Null for a job or a value.</summary>
    private static string? Service(AspireManifest manifest, string name)
    {
        for (var i = 0; i < 8 && manifest.Resources.TryGetValue(name, out var resource); i++)
        {
            if (resource.IsDeployable)
            {
                return name;
            }

            if (resource.Parent is null)
            {
                return null;
            }

            name = resource.Parent;
        }

        return null;
    }

    private static bool TryAdd(Dictionary<string, SortedSet<string>> edges, string service, string dependency)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([dependency]);
        while (pending.TryPop(out var current))
        {
            if (current == service)
            {
                return false;
            }

            if (seen.Add(current))
            {
                foreach (var next in edges[current])
                {
                    pending.Push(next);
                }
            }
        }

        edges[service].Add(dependency);
        return true;
    }
}
