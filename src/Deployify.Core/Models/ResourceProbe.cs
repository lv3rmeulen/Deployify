using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Deployify.Core.Models;

/// <summary>
/// An HTTP health probe the AppHost gives a resource with Aspire's <c>WithHttpProbe</c>. Aspire's manifest leaves
/// probes out; <c>AddDeployify()</c> writes them into its manifest entry (see <see cref="TargetSettings"/>).
/// </summary>
/// <param name="Type"><c>startup</c>, <c>readiness</c> or <c>liveness</c>.</param>
/// <param name="Endpoint">The name of the endpoint to call.</param>
/// <param name="Path">The path to call, such as <c>/health</c>.</param>
public sealed record ResourceProbe(string Type, string Endpoint, string Path)
{
    public const string Startup = "startup";
    public const string Readiness = "readiness";
    public const string Liveness = "liveness";

    /// <summary>The name of the probes in the manifest entry's <c>settings</c>.</summary>
    public const string ManifestKey = "probes";

    public int? InitialDelaySeconds { get; init; }

    public int? PeriodSeconds { get; init; }

    public int? TimeoutSeconds { get; init; }

    public int? FailureThreshold { get; init; }

    public int? SuccessThreshold { get; init; }

    /// <summary>The resource's probes, at most one of each type: the last one counts.</summary>
    public static IReadOnlyList<ResourceProbe> Read(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? [.. (JsonSerializer.Deserialize<List<ResourceProbe>>(json, JsonOptions) ?? []).GroupBy(p => p.Type, StringComparer.Ordinal).Select(g => g.Last())]
            : [];

    /// <summary>
    /// The endpoint to call in a deployment, and whether the container itself speaks HTTPS there, or null when the
    /// resource has no <see cref="Endpoint"/>. A project has an http and an https endpoint, but without a certificate
    /// it only serves http. A container brings its own TLS, so its https endpoint is what it says.
    /// </summary>
    public (string Name, bool Https)? EndpointOf(AspireResource resource)
    {
        static bool IsHttps(AspireBinding binding) => string.Equals(binding.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        if (resource.Bindings is not { } bindings || !bindings.TryGetValue(Endpoint, out var binding))
        {
            return null;
        }

        var plain = resource.IsProject ? bindings.FirstOrDefault(b => b.Value.IsHttp && !IsHttps(b.Value)).Key : null;
        return IsHttps(binding) && plain is not null ? (plain, false) : (Endpoint, IsHttps(binding));
    }

    /// <summary>How long a startup probe gives an app, with Kubernetes' defaults for what it leaves out.</summary>
    public long StartSeconds()
        => Math.Max(0, InitialDelaySeconds ?? 0) +
           (long)(PeriodSeconds is >= 1 and var period ? period : 10) * (FailureThreshold is >= 1 and var failures ? failures : 3);

    /// <summary>The path, starting with a slash.</summary>
    public string RootedPath() => Path.StartsWith('/') ? Path : "/" + Path;

    /// <summary>How probes are written in the manifest.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
