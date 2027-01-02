using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// One service's settings on Azure Container Apps, from the AppHost (<c>WithDeployifyContainerApp</c>) or from the
/// target's <c>services</c> setting, keyed by its Aspire resource name, which wins:
/// <c>"services": { "api": { "cpu": 1, "maxReplicas": 10 } }</c>. Besides the common settings, any property of the
/// Container App can be set, by its name in Azure's Container Apps template reference.
/// </summary>
public sealed class AcaServiceSettings
{
    /// <summary>The target's name in the manifest entry that <c>AddDeployify()</c> writes.</summary>
    public const string ManifestKey = "azureContainerApps";

    /// <summary>CPU cores, e.g. 0.5. With only one of CPU and memory set, the other follows at 2 Gi per core.</summary>
    public double? Cpu { get; set; }

    /// <summary>Memory, e.g. "1Gi".</summary>
    public string? Memory { get; set; }

    /// <summary>Minimum number of replicas.</summary>
    public int? MinReplicas { get; set; }

    /// <summary>Maximum number of replicas.</summary>
    public int? MaxReplicas { get; set; }

    /// <summary>
    /// Domains of your own, each with a certificate (see <see cref="AddCustomDomain"/>). Null: none asked for. An
    /// environment's list replaces the AppHost's; an empty one takes them away.
    /// </summary>
    public List<AcaCustomDomain>? CustomDomains { get; set; }

    /// <summary>
    /// Serves the app at <paramref name="domain"/> too, over HTTPS. Once the app runs and the domain's DNS records are
    /// there, Deployify binds the domain; until then, apply says which records to create.
    /// </summary>
    /// <param name="domain">The domain, e.g. "www.example.com".</param>
    /// <param name="certificate">
    /// The name or resource ID of a certificate in the Container Apps environment; null for Azure's free one.
    /// </param>
    public AcaServiceSettings AddCustomDomain(string domain, string? certificate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        (CustomDomains ??= []).Add(new AcaCustomDomain { Name = domain, Certificate = certificate });
        return this;
    }

    /// <summary>Anything else of the service's own container: <c>probes</c>, <c>volumeMounts</c>, …</summary>
    public JsonObject Container { get; set; } = [];

    /// <summary>
    /// Anything else of the Container App, from the top: <c>identity</c>, <c>tags</c>, <c>properties</c>. The
    /// properties below are places in it.
    /// </summary>
    public JsonObject Resource { get; set; } = [];

    /// <summary>The app's <c>properties</c>: <c>workloadProfileName</c>, …</summary>
    [JsonIgnore]
    public JsonObject Properties => Child(Resource, "properties");

    /// <summary><c>properties.configuration</c>: settings of the app as a whole.</summary>
    [JsonIgnore]
    public JsonObject Configuration => Child(Properties, "configuration");

    /// <summary><c>properties.configuration.ingress</c>: <c>stickySessions</c>, <c>ipSecurityRestrictions</c>, …</summary>
    [JsonIgnore]
    public JsonObject Ingress => Child(Configuration, "ingress");

    /// <summary><c>properties.template</c>: settings of each revision, such as <c>initContainers</c> and sidecars in <c>containers</c>.</summary>
    [JsonIgnore]
    public JsonObject Template => Child(Properties, "template");

    /// <summary><c>properties.template.scale</c>: <c>rules</c>, <c>cooldownPeriod</c>, …</summary>
    [JsonIgnore]
    public JsonObject Scale => Child(Template, "scale");

    private static JsonObject Child(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing)
        {
            return existing;
        }

        var child = new JsonObject();
        parent[name] = child;
        return child;
    }

    /// <summary>As the AppHost writes them into the manifest; <see cref="FromManifest"/> reads them back.</summary>
    public JsonObject ToManifest() => JsonSerializer.SerializeToNode(this, s_manifest)!.AsObject();

    private static readonly JsonSerializerOptions s_manifest = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// The settings the AppHost gave <paramref name="resource"/>, or null: those of <c>WithDeployifyContainerApp</c>, over
    /// those of Aspire's own <c>PublishAsAzureContainerApp</c>.
    /// </summary>
    public static AcaServiceSettings? FromManifest(AspireResource resource)
    {
        var own = resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<AcaServiceSettings>(json, s_manifest)
            : null;
        return FromAspire(resource) is { } aspire ? Combine(aspire, own) : own;
    }

    /// <summary>What the AppHost set with Aspire's own <c>PublishAsAzureContainerApp</c>, or null.</summary>
    internal static AcaServiceSettings? FromAspire(AspireResource resource)
        => AspireContainerApp.Read(resource) is { } customization ? customization.Settings.Deserialize<AcaServiceSettings>(s_manifest)!.Normalized() : null;

    // ── Combining ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The AppHost's settings with the environment's over them; null when there are neither. Each side's CPU and
    /// memory are completed first, so an environment that only changes the CPU doesn't keep the AppHost's memory.
    /// </summary>
    internal static AcaServiceSettings? Combine(AcaServiceSettings? appHost, AcaServiceSettings? environment)
    {
        if (appHost is null && environment is null)
        {
            return null;
        }

        var (low, high) = ((appHost ?? new()).Normalized(), (environment ?? new()).Normalized());
        AcaSpecMerge.Merge(low.Container, high.Container, keepNulls: true);
        AcaSpecMerge.Merge(low.Resource, high.Resource, keepNulls: true);
        return new AcaServiceSettings
        {
            Cpu = high.Cpu ?? low.Cpu, Memory = high.Memory ?? low.Memory,
            MinReplicas = high.MinReplicas ?? low.MinReplicas, MaxReplicas = high.MaxReplicas ?? low.MaxReplicas,
            CustomDomains = high.CustomDomains ?? low.CustomDomains,
            Container = low.Container, Resource = low.Resource
        };
    }

    /// <summary>
    /// A copy in which the common settings are in their own properties, also when they were set by their Azure name
    /// (<c>Scale["minReplicas"]</c>), since Deployify works with them.
    /// </summary>
    private AcaServiceSettings Normalized()
    {
        var copy = new AcaServiceSettings
        {
            Cpu = Cpu, Memory = Memory, MinReplicas = MinReplicas, MaxReplicas = MaxReplicas,
            Container = Container.DeepClone().AsObject(), Resource = Resource.DeepClone().AsObject(),
            CustomDomains = CustomDomains?.Select(d => d.Normalized()).ToList()
        };
        if (copy.Container["resources"] is JsonObject resources)
        {
            copy.Cpu ??= Number(Take(resources, "cpu"));
            copy.Memory ??= Take(resources, "memory")?.ToString();
        }

        if (copy.Resource["properties"]?["template"]?["scale"] is JsonObject scale)
        {
            copy.MinReplicas ??= (int?)Number(Take(scale, "minReplicas"));
            copy.MaxReplicas ??= (int?)Number(Take(scale, "maxReplicas"));
        }

        if (copy is { Cpu: { } cpu, Memory: null })
        {
            copy.Memory = (cpu * 2).ToString("0.###", CultureInfo.InvariantCulture) + "Gi";
        }
        else if (copy is { Cpu: null, Memory: { } memory } && Gibibytes(memory) is { } gi)
        {
            copy.Cpu = gi / 2;
        }

        return copy;
    }

    private static JsonNode? Take(JsonObject from, string name)
    {
        var value = from[name];
        from.Remove(name);
        return value;
    }

    private static double? Number(JsonNode? node)
        => double.TryParse(node?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static double? Gibibytes(string memory)
        => memory.EndsWith("Gi", StringComparison.Ordinal) &&
           double.TryParse(memory[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var gi) && gi > 0 ? gi : null;

    // ── Checking ──────────────────────────────────────────────────────────────

    /// <summary>The scale rules, besides the HTTP one Container Apps adds itself: an app with one can scale to zero and back.</summary>
    internal bool HasScaleRules => Resource["properties"]?["template"]?["scale"]?["rules"] is JsonArray { Count: > 0 };

    /// <summary>Why <paramref name="app"/> can't be deployed with these settings, or null.</summary>
    internal string? Problem(AcaApp app)
    {
        var of = $"The Container App settings of '{app.Name}'";
        if (Cpu is <= 0)
        {
            return $"{of} ask for {Cpu.Value.ToString(CultureInfo.InvariantCulture)} CPU cores; it must be more than 0.";
        }

        if (Memory is not null && Gibibytes(Memory) is null)
        {
            return $"{of} ask for '{Memory}' memory; write it in Gi, such as \"1Gi\".";
        }

        if (MinReplicas is < 0 || MaxReplicas is < 0)
        {
            return $"{of} ask for a negative number of replicas.";
        }

        foreach (var (path, why) in s_reserved)
        {
            JsonNode? node = Resource;
            foreach (var part in path.Split('.'))
            {
                node = (node as JsonObject)?[part];
            }

            if (node is not null)
            {
                return $"{of} set '{path}'. {why}";
            }
        }

        if (Container["name"] is not null || Container["image"] is not null)
        {
            return $"{of} set the container's name or image, which come from the AppHost and the environment's image tag.";
        }

        if ((Resource["properties"]?["template"]?["containers"] as JsonArray ?? []).Any(c => c?["name"]?.ToString() is not { Length: > 0 } name || name == app.Name))
        {
            return $"{of} have a container in 'containers' without a name, or with the service's own. That list is for sidecars; " +
                   "the service's own container is 'container'.";
        }

        return Resource["properties"]?["configuration"]?["ingress"] is JsonObject { Count: > 0 } &&
               app.IngressType != AcaIngressType.None && !AcaManifestGenerator.HasIngress(app)
            ? $"{of} set ingress, but the service has no endpoint. Add one in the AppHost."
            : null;
    }

    /// <summary>Why <paramref name="app"/> can't have its custom domains, or null. For after <see cref="ResolveAsync(Func{string, Task{string}})"/>.</summary>
    internal string? DomainProblem(AcaApp app)
    {
        if (app.CustomDomains.Count == 0)
        {
            return null;
        }

        var of = $"The Container App settings of '{app.Name}'";
        if (app.CustomDomains.Select(d => d.Problem()).FirstOrDefault(p => p is not null) is { } problem)
        {
            return $"{of} have a custom domain that can't be used: {problem}.";
        }

        var ingress = Resource["properties"]?["configuration"]?["ingress"];
        if (ingress?["customDomains"] is not null)
        {
            return $"{of} have custom domains both in 'customDomains' and in ingress. Use the first: Deployify can't bind a domain of the other.";
        }

        if (!AcaManifestGenerator.HasHttpIngress(app))
        {
            return $"{of} have a custom domain, but the service has no HTTP endpoint. Add one in the AppHost.";
        }

        var isPublic = ingress?["external"] is JsonValue external && external.TryGetValue<bool>(out var set)
            ? set
            : app.IngressType == AcaIngressType.External && app.Ports.Any(p => p is { IsIngress: true, IsExternal: true });
        return isPublic || app.CustomDomains.FirstOrDefault(d => d.IsManaged) is not { } managed
            ? null
            : $"{of} ask for a free certificate for '{managed.Name}', but the service isn't public, so Azure can't check the domain. " +
              "Mark its endpoint external in the AppHost (WithExternalHttpEndpoints), or give the domain a certificate of your own.";
    }

    private static readonly (string Path, string Why)[] s_reserved =
    [
        ("name", "The app is named after its service and aca.appPrefix."),
        ("type", "It is always a Container App."),
        ("location", "It comes from aca.location."),
        ("properties.environmentId", "It comes from aca.environmentName."),
        ("properties.managedEnvironmentId", "It comes from aca.environmentName."),
        ("properties.configuration.activeRevisionsMode", "It follows the service's rollout strategy."),
        ("properties.configuration.ingress.traffic", "Rollouts split the traffic."),
        ("properties.template.revisionSuffix", "Every deploy needs a new one, which Container Apps makes up.")
    ];

    // ── Applying ──────────────────────────────────────────────────────────────

    /// <summary>Resolves the placeholders (<c>{param.value}</c>) in every string, in place.</summary>
    internal async Task ResolveAsync(Func<string, Task<string>> resolve)
    {
        await ResolveAsync(Container, resolve);
        await ResolveAsync(Resource, resolve);
        foreach (var domain in CustomDomains ?? [])
        {
            domain.Name = domain.Name.Contains('{') ? await resolve(domain.Name) : domain.Name;
            domain.Certificate = domain.Certificate?.Contains('{') == true ? await resolve(domain.Certificate) : domain.Certificate;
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

    /// <summary>Lays the settings over the generated spec of an app.</summary>
    internal void ApplyTo(JsonObject spec, AcaApp app)
    {
        var resource = Resource.DeepClone().AsObject();
        if (!AcaManifestGenerator.HasIngress(app))
        {
            // ingressType None: this environment gives no app ingress, whatever the AppHost sets for it.
            (resource["properties"]?["configuration"] as JsonObject)?.Remove("ingress");
        }

        AcaSpecMerge.Merge(OwnContainer(spec), Container);
        AcaSpecMerge.Merge(spec, resource);
    }

    /// <summary>Lays the settings a run-once job can have over its generated spec: it has no ingress, scale or Dapr.</summary>
    internal void ApplyToJob(JsonObject spec)
    {
        var resource = new JsonObject();
        Copy(Resource, resource, "identity", "tags");
        var properties = Child(resource, "properties");
        Copy(Resource["properties"], properties, "workloadProfileName");
        Copy(Resource["properties"]?["configuration"], Child(properties, "configuration"), "secrets", "registries");
        Copy(Resource["properties"]?["template"], Child(properties, "template"), "containers", "initContainers", "volumes");
        AcaSpecMerge.Merge(OwnContainer(spec), Container);
        AcaSpecMerge.Merge(spec, resource);
    }

    private static JsonObject OwnContainer(JsonObject spec) => spec["properties"]!["template"]!["containers"]![0]!.AsObject();

    private static void Copy(JsonNode? from, JsonObject to, params string[] names)
    {
        foreach (var name in names)
        {
            if (from?[name] is { } value)
            {
                to[name] = value.DeepClone();
            }
        }
    }
}

/// <summary>Lays one piece of a Container App spec over another.</summary>
internal static class AcaSpecMerge
{
    /// <summary>
    /// What tells the items apart that replace each other whole: probes, one of each type. Merged, one would have
    /// both an HTTP and a TCP check.
    /// </summary>
    private const string WholeItemKey = "type";

    /// <summary>What tells the items of a list apart: env vars, secrets, containers and volumes; registries; volume mounts.</summary>
    private static readonly string[] s_keys = ["name", "server", "mountPath"];

    /// <summary>
    /// Objects merge, and lists whose items have a name (or a registry's server, a mount's path) merge by it, so
    /// what Deployify generated stays. Probes replace the one of their type. Anything else is replaced; null removes. Empty objects change nothing.
    /// </summary>
    public static void Merge(JsonObject target, JsonObject over, bool keepNulls = false)
    {
        foreach (var (name, value) in over)
        {
            switch (value)
            {
                case null when keepNulls: // to remove it from the generated spec later
                    target[name] = null;
                    break;
                case null:
                    target.Remove(name);
                    break;
                case JsonObject o:
                    var merged = target[name] as JsonObject ?? [];
                    Merge(merged, o, keepNulls);
                    if (merged.Count > 0 && merged.Parent is null)
                    {
                        target[name] = merged;
                    }

                    break;
                case JsonArray items when target[name] is JsonArray existing && Key(existing, items) is { } key:
                    foreach (var item in items.Select(i => i!.AsObject()))
                    {
                        if (existing.FirstOrDefault(e => string.Equals(e![key]!.ToString(), item[key]!.ToString(),
                                key == WholeItemKey ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) is JsonObject same)
                        {
                            if (key == WholeItemKey)
                            {
                                existing[existing.IndexOf(same)] = item.DeepClone();
                                continue;
                            }

                            Merge(same, item, keepNulls);
                        }
                        else
                        {
                            existing.Add(item.DeepClone());
                        }
                    }

                    break;
                default:
                    target[name] = value.DeepClone();
                    break;
            }
        }
    }

    private static string? Key(JsonArray a, JsonArray b)
        => s_keys.Append(WholeItemKey).FirstOrDefault(key => a.Concat(b).All(i => i is JsonObject o && o[key] is not null));
}
