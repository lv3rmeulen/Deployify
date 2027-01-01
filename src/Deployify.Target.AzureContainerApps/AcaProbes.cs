using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>One HTTP probe of an app's container.</summary>
/// <param name="Type">Container Apps' name for it: <c>Startup</c>, <c>Readiness</c> or <c>Liveness</c>.</param>
/// <param name="Https">The container itself speaks HTTPS on the port.</param>
public sealed record AcaProbe(
    string Type, int Port, string Path, bool Https, int? InitialDelaySeconds, int? PeriodSeconds, int? TimeoutSeconds,
    int? FailureThreshold, int? SuccessThreshold)
{
    public Dictionary<string, object> ToSpec()
    {
        var spec = new Dictionary<string, object>
        {
            ["type"] = Type,
            ["httpGet"] = new Dictionary<string, object> { ["path"] = Path, ["port"] = Port, ["scheme"] = Https ? "HTTPS" : "HTTP" }
        };
        void Add(string name, int? value, int min)
        {
            // Below the minimum means "not set": Container Apps has no zero delay, and its default is none.
            if (value >= min)
            {
                spec[name] = value.Value;
            }
        }

        Add("initialDelaySeconds", InitialDelaySeconds, 1);
        Add("periodSeconds", PeriodSeconds, 1);
        Add("timeoutSeconds", TimeoutSeconds, 1);
        Add("failureThreshold", FailureThreshold, 1);
        Add("successThreshold", SuccessThreshold, 1);
        return spec;
    }

    public override string ToString() => $"{Type.ToLowerInvariant()} {Path} on {Port.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// The HTTP probes of an app: the AppHost's (<c>WithHttpProbe</c>), and for the types it doesn't have, the
/// environment's <see cref="AcaTargetConfig.HealthCheckPath"/> and <see cref="AcaTargetConfig.HealthCheckLivenessPath"/>.
/// Container Apps itself adds a TCP probe on the ingress port for every type that's left.
/// </summary>
public static class AcaProbes
{
    /// <summary>The longest Container Apps waits before a container's first probe.</summary>
    private const int MaxInitialDelaySeconds = 60;

    /// <param name="port">The container port of one of the resource's bindings.</param>
    /// <returns>The probes, and why they can't be deployed, or null.</returns>
    public static (IReadOnlyList<AcaProbe> Probes, string? Problem) For(
        string service, AspireResource resource, AcaTargetConfig config, Func<string, int> port)
    {
        var bindings = resource.Bindings ?? [];
        var probes = new List<AcaProbe>();
        foreach (var probe in ResourceProbe.Read(resource))
        {
            if (probe.EndpointOf(resource) is not { } endpoint)
            {
                return ([], $"The {probe.Type} probe of '{service}' calls its endpoint '{probe.Endpoint}', which isn't in the manifest.");
            }

            if (probe.InitialDelaySeconds > MaxInitialDelaySeconds)
            {
                return ([], $"The {probe.Type} probe of '{service}' waits {probe.InitialDelaySeconds} seconds before its first call, and Container " +
                            $"Apps waits at most {MaxInitialDelaySeconds}. For an app that starts slowly, use a startup probe with a higher failureThreshold.");
            }

            probes.Add(new AcaProbe(Name(probe.Type), port(endpoint.Name), probe.RootedPath(), endpoint.Https,
                probe.InitialDelaySeconds, probe.PeriodSeconds, probe.TimeoutSeconds, probe.FailureThreshold, probe.SuccessThreshold));
        }

        // The environment's paths are for every service, so only where an HTTP/1.1 call can work: a gRPC endpoint
        // would turn it down, and the app would be restarted over and over.
        if (AcaManifestGenerator.IngressBinding(resource, config.IngressType) is { } main && bindings[main].Transport != "http2")
        {
            void Default(string type, string? path, int delay, int period, int failures)
            {
                if (!string.IsNullOrWhiteSpace(path) && probes.All(p => p.Type != Name(type)))
                {
                    probes.Add(new AcaProbe(Name(type), port(main), Rooted(path), IsHttps(bindings[main]), delay, period, 5, failures, null));
                }
            }

            // Readiness has the timing of the TCP probe Container Apps would add, so an app gets as long as before.
            Default(ResourceProbe.Readiness, config.HealthCheckPath, 3, 5, 48);
            Default(ResourceProbe.Liveness, config.HealthCheckLivenessPath, 15, 20, 3);
        }

        return ([.. probes.OrderBy(p => p.Type, StringComparer.Ordinal)], null);
    }

    private static bool IsHttps(AspireBinding binding) => string.Equals(binding.Scheme, "https", StringComparison.OrdinalIgnoreCase);

    private static string Rooted(string path) => path.StartsWith('/') ? path : "/" + path;

    private static string Name(string type) => type switch
    {
        ResourceProbe.Startup => "Startup",
        ResourceProbe.Readiness => "Readiness",
        _ => "Liveness"
    };
}
