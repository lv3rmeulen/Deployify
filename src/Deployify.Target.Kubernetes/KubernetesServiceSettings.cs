using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// One service's settings on Kubernetes, from the AppHost (<c>WithDeployifyKubernetes</c>) or from the target's
/// <c>services</c> setting, keyed by its Aspire resource name, which wins:
/// <c>"services": { "api": { "memoryLimit": "2Gi" } }</c>. Besides CPU and memory, any property of the service's pod and
/// Deployment can be set, by its name in the Kubernetes API. Every target that deploys to Kubernetes uses them.
/// </summary>
public sealed class KubernetesServiceSettings
{
    /// <summary>The target's name in the manifest entry that <c>AddDeployify()</c> writes.</summary>
    public const string ManifestKey = "kubernetes";

    /// <summary>CPU the container asks for, e.g. "250m". An empty string asks for none.</summary>
    public string? CpuRequest { get; set; }

    /// <summary>The most CPU the container gets, e.g. "1". An empty string sets no limit.</summary>
    public string? CpuLimit { get; set; }

    /// <summary>Memory the container asks for, e.g. "256Mi". An empty string asks for none.</summary>
    public string? MemoryRequest { get; set; }

    /// <summary>The most memory the container gets, e.g. "2Gi". An empty string sets no limit.</summary>
    public string? MemoryLimit { get; set; }

    /// <summary>Scales the service by its load: how many pods it runs at least and at most, and the CPU or memory to aim for.</summary>
    public KubernetesAutoscaling? Autoscaling { get; set; }

    /// <summary>
    /// Hosts of your own (see <see cref="AddHost"/>), instead of the one Deployify makes up from the service's name and
    /// <c>ingressBaseDomain</c>. Null: none asked for. An environment's list replaces the AppHost's; an empty one takes them away.
    /// </summary>
    public List<KubernetesHost>? Hosts { get; set; }

    /// <summary>
    /// Serves the service at <paramref name="host"/>, through its Ingress, HTTPRoute or OpenShift Route. Services can share a
    /// host, each with a path of its own; the longest path that fits a request wins.
    /// </summary>
    /// <param name="host">The host, e.g. "www.example.com".</param>
    /// <param name="path">The path that leads to the service, with everything below it. The service gets it unchanged.</param>
    public KubernetesServiceSettings AddHost(string host, string path = "/")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        (Hosts ??= []).Add(new KubernetesHost { Host = host, Path = path });
        return this;
    }

    /// <summary>Annotations of the service's Ingress, over those of <c>kubernetes.ingressAnnotations</c>.</summary>
    public Dictionary<string, string> IngressAnnotations { get; set; } = [];

    /// <summary>Labels of the pods, besides Deployify's own.</summary>
    public Dictionary<string, string> PodLabels { get; set; } = [];

    /// <summary>Annotations of the pods, besides Deployify's own.</summary>
    public Dictionary<string, string> PodAnnotations { get; set; } = [];

    /// <summary>Anything else of the service's own container: <c>lifecycle</c>, <c>securityContext</c>, <c>volumeMounts</c>, …</summary>
    public JsonObject Container { get; set; } = [];

    /// <summary>
    /// Anything else of the pod (<c>spec.template.spec</c>): <c>nodeSelector</c>, <c>tolerations</c>, <c>affinity</c>,
    /// <c>initContainers</c>, sidecars in <c>containers</c>, …
    /// </summary>
    public JsonObject Pod { get; set; } = [];

    /// <summary>Anything else of the Deployment, from the top: <c>metadata.annotations</c>, <c>spec.strategy</c>, …</summary>
    public JsonObject Deployment { get; set; } = [];

    /// <summary>As the AppHost writes them into the manifest; <see cref="FromManifest"/> reads them back.</summary>
    public JsonObject ToManifest() => JsonSerializer.SerializeToNode(this, s_manifest)!.AsObject();

    private static readonly JsonSerializerOptions s_manifest = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The settings the AppHost gave <paramref name="resource"/>, or null.</summary>
    public static KubernetesServiceSettings? FromManifest(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<KubernetesServiceSettings>(json, s_manifest)
            : null;

    // ── Preparing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// A copy to change, in which CPU and memory are in their own properties, also when they were set by their
    /// Kubernetes name (<c>Container["resources"]</c>), since Deployify works with them.
    /// </summary>
    internal KubernetesServiceSettings Normalized()
    {
        var copy = new KubernetesServiceSettings
        {
            CpuRequest = CpuRequest, CpuLimit = CpuLimit, MemoryRequest = MemoryRequest, MemoryLimit = MemoryLimit,
            Autoscaling = Autoscaling?.Copy(),
            Hosts = Hosts?.Where(h => h is not null).Select(h => new KubernetesHost { Host = h.Host, Path = h.Path }).ToList(),
            IngressAnnotations = new(IngressAnnotations ?? [], StringComparer.Ordinal),
            PodLabels = new(PodLabels ?? [], StringComparer.Ordinal), PodAnnotations = new(PodAnnotations ?? [], StringComparer.Ordinal),
            Container = Copy(Container), Pod = Copy(Pod), Deployment = Copy(Deployment)
        };
        if (copy.Container.TryGetPropertyValue("resources", out var node))
        {
            if (node is null)
            {
                copy.Container.Remove("resources");
                (copy.CpuRequest, copy.CpuLimit) = (copy.CpuRequest ?? "", copy.CpuLimit ?? "");
                (copy.MemoryRequest, copy.MemoryLimit) = (copy.MemoryRequest ?? "", copy.MemoryLimit ?? "");
            }
            else if (node is JsonObject resources)
            {
                copy.CpuRequest = Take(resources, "requests", "cpu", copy.CpuRequest);
                copy.MemoryRequest = Take(resources, "requests", "memory", copy.MemoryRequest);
                copy.CpuLimit = Take(resources, "limits", "cpu", copy.CpuLimit);
                copy.MemoryLimit = Take(resources, "limits", "memory", copy.MemoryLimit);
            }
        }

        return copy;

        static JsonObject Copy(JsonObject? from) => from?.DeepClone().AsObject() ?? [];
    }

    /// <summary>Takes a quantity out of <c>resources</c>; null there removes it, which an empty string does here.</summary>
    private static string? Take(JsonObject resources, string kind, string name, string? own)
    {
        if (resources.TryGetPropertyValue(kind, out var node) && node is null)
        {
            return own ?? "";
        }

        if (node is not JsonObject quantities || !quantities.TryGetPropertyValue(name, out var value))
        {
            return own;
        }

        quantities.Remove(name);
        return own ?? value?.ToString() ?? "";
    }

    /// <summary>Resolves the placeholders (<c>{param.value}</c>) in every string, in place.</summary>
    internal async Task ResolveAsync(Func<string, Task<string>> resolve)
    {
        foreach (var host in Hosts ?? [])
        {
            host.Host = host.Host?.Contains('{') == true ? await resolve(host.Host) : host.Host ?? "";
        }

        foreach (var texts in new[] { IngressAnnotations, PodLabels, PodAnnotations })
        {
            foreach (var key in texts.Where(t => t.Value?.Contains('{') == true).Select(t => t.Key).ToList())
            {
                texts[key] = await resolve(texts[key]);
            }
        }

        foreach (var part in new[] { Container, Pod, Deployment })
        {
            await ResolveAsync(part, resolve);
        }
    }

    private static async Task ResolveAsync(JsonNode? node, Func<string, Task<string>> resolve)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (Placeholder(o[key]) is { } text)
                    {
                        o[key] = await resolve(text);
                    }
                    else
                    {
                        await ResolveAsync(o[key], resolve);
                    }
                }

                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (Placeholder(a[i]) is { } text)
                    {
                        a[i] = await resolve(text);
                    }
                    else
                    {
                        await ResolveAsync(a[i], resolve);
                    }
                }

                break;
        }
    }

    private static string? Placeholder(JsonNode? node)
        => node is JsonValue value && value.GetValueKind() == JsonValueKind.String && value.ToString() is var text && text.Contains('{') ? text : null;

    // ── CPU and memory ────────────────────────────────────────────────────────

    /// <summary>
    /// Lays this side's CPU and memory over <paramref name="svc"/>'s. Kubernetes refuses a request above its limit, so when
    /// only one of the two is set here and the other, from a lower level, no longer fits, that one follows.
    /// </summary>
    internal void ApplyResources(KubernetesServiceManifest svc)
    {
        (svc.CpuRequest, svc.CpuLimit) = Fit(svc, "CPU", svc.CpuRequest, svc.CpuLimit, CpuRequest, CpuLimit);
        (svc.MemoryRequest, svc.MemoryLimit) = Fit(svc, "memory", svc.MemoryRequest, svc.MemoryLimit, MemoryRequest, MemoryLimit);
    }

    private static (string Request, string Limit) Fit(
        KubernetesServiceManifest svc, string what, string request, string limit, string? ownRequest, string? ownLimit)
    {
        foreach (var own in new[] { ownRequest, ownLimit })
        {
            if (!string.IsNullOrWhiteSpace(own) && Quantity(own) is null)
            {
                throw Invalid(svc.ServiceName, $"ask for '{own}' {what}, which isn't a Kubernetes quantity such as " +
                                               (what == "CPU" ? "\"250m\" or \"1\"." : "\"256Mi\" or \"2Gi\"."));
            }
        }

        request = ownRequest?.Trim() ?? request;
        limit = ownLimit?.Trim() ?? limit;
        if (Quantity(request) is not { } least || Quantity(limit) is not { } most || least <= most || (ownRequest is null && ownLimit is null))
        {
            return (request, limit);
        }

        return ownRequest is null ? (limit, limit)
            : ownLimit is null ? (request, request)
            : throw Invalid(svc.ServiceName, $"ask for {request} {what}, more than its limit of {limit}.");
    }

    /// <summary>The number a Kubernetes quantity stands for (<c>250m</c>, <c>1.5</c>, <c>256Mi</c>, <c>1G</c>), or null when it isn't one.</summary>
    internal static decimal? Quantity(string text)
    {
        text = text.Trim();
        var (suffix, factor) = s_suffixes.FirstOrDefault(s => text.EndsWith(s.Suffix, StringComparison.Ordinal), (Suffix: "", Factor: 1m));
        return decimal.TryParse(text[..^suffix.Length], NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
               && number <= 1_000_000_000_000_000m
            ? number * factor
            : null;
    }

    private static readonly (string Suffix, decimal Factor)[] s_suffixes =
    [
        ("Ki", 1024m), ("Mi", 1024m * 1024), ("Gi", 1024m * 1024 * 1024), ("Ti", 1024m * 1024 * 1024 * 1024),
        ("m", 0.001m), ("k", 1000m), ("M", 1_000_000m), ("G", 1_000_000_000m), ("T", 1_000_000_000_000m)
    ];

    // ── Checking ──────────────────────────────────────────────────────────────

    /// <summary>Throws when <paramref name="svc"/> can't be deployed with these settings. For after <see cref="Normalized"/>.</summary>
    internal void Check(KubernetesServiceManifest svc)
    {
        foreach (var (where, path, why) in s_reserved)
        {
            JsonNode? node = where switch { "container" => Container, "pod" => Pod, _ => Deployment };
            var parts = path.Split('.');
            foreach (var part in parts[..^1])
            {
                node = (node as JsonObject)?[part];
            }

            if ((node as JsonObject)?.ContainsKey(parts[^1]) == true)
            {
                throw Invalid(svc.ServiceName, $"set '{path}' of the {where}. {why}");
            }
        }

        foreach (var name in new[] { "metadata", "spec" })
        {
            if (Deployment.TryGetPropertyValue(name, out var part) && part is not JsonObject)
            {
                throw Invalid(svc.ServiceName, $"replace '{name}' of the Deployment, which it can't do without.");
            }
        }

        foreach (var (key, isLabel) in PodLabels.Keys.Concat(Keys("labels")).Select(k => (k, true))
                     .Concat(PodAnnotations.Keys.Concat(Keys("annotations")).Select(k => (k, false))))
        {
            if ((isLabel && (key is "app" or "app.kubernetes.io/managed-by")) || key.StartsWith("deployify/", StringComparison.Ordinal))
            {
                throw Invalid(svc.ServiceName, $"set the {(isLabel ? "label" : "annotation")} '{key}', which Deployify uses to find the service's objects.");
            }
        }

        if (Pod.TryGetPropertyValue("containers", out var containers) &&
            (containers is not JsonArray list || list.Any(c => c?["name"]?.ToString() is not { Length: > 0 } name || name == svc.ServiceName)))
        {
            throw Invalid(svc.ServiceName, "have a container in the pod's 'containers' without a name, or with the service's own. That list is " +
                                           "for sidecars; the service's own container is 'container'.");
        }

        if (svc.NeedsServiceAccount && (Pod.ContainsKey("serviceAccountName") || Pod.ContainsKey("serviceAccount")))
        {
            throw Invalid(svc.ServiceName, "set the pod's service account, but the secret backend gives the service one of its own to read its secrets with.");
        }

        IEnumerable<string> Keys(string name) => (Deployment["metadata"]?[name] as JsonObject)?.Select(p => p.Key) ?? [];
    }

    private static readonly (string Where, string Path, string Why)[] s_reserved =
    [
        ("container", "name", "It is the service's name."),
        ("container", "image", "It comes from the AppHost and the environment's image tag."),
        ("pod", "restartPolicy", "A Deployment's pods always restart, and a run-once job's never do."),
        ("Deployment", "apiVersion", "It is always an apps/v1 Deployment."),
        ("Deployment", "kind", "It is always an apps/v1 Deployment."),
        ("Deployment", "metadata.name", "It is the service's name."),
        ("Deployment", "metadata.namespace", "It comes from namespacePrefix or namespace."),
        ("Deployment", "spec.replicas", "Use WithReplicas in the AppHost, count in serviceOverrides, or the autoscaling setting."),
        ("Deployment", "spec.selector", "It is how the Deployment and its rollouts find the pods."),
        ("Deployment", "spec.template", "Use the settings for the pod, its labels and annotations, and the container.")
    ];

    internal static InvalidOperationException Invalid(string service, string problem)
        => new($"The Kubernetes settings of '{service}' {problem}");
}
