using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Deployify.Core.Models;

/// <summary>
/// What the AppHost changes about a Container App, or a job there, with Aspire's own <c>PublishAsAzureContainerApp</c>.
/// Aspire writes the outcome into the workload's Bicep file, among everything it generates itself. What Aspire generates
/// is left out here, since Deployify generates that too. The rest is kept as an annotation, so a manifest read back from
/// state, without that file, still has it.
/// </summary>
public static partial class AspireContainerApp
{
    /// <summary>The name of the annotation, among those of <see cref="TargetSettings"/>.</summary>
    public const string ManifestKey = "azureContainerAppsFromAspire";

    /// <summary>
    /// The customizations. <paramref name="Settings"/> has what <c>WithDeployifyContainerApp</c> would write for them:
    /// <c>container</c> and <c>resource</c>. <paramref name="Left"/> names the properties that can't be taken over.
    /// </summary>
    public sealed record Customization(JsonObject Settings, IReadOnlyList<string> Left);

    /// <summary>The customizations of <paramref name="resource"/>, or null.</summary>
    public static Customization? Read(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<Customization>(json)
            : null;

    /// <summary>What Aspire sets itself, or what Deployify sets from the manifest or the environment, by section.</summary>
    private static readonly Dictionary<string, string[]> s_generated = new(StringComparer.Ordinal)
    {
        [""] = ["name", "location", "identity", "dependsOn", "properties", "tags"],
        ["tags"] = ["aspire-resource-name"],
        ["properties"] = ["configuration", "template", "environmentId"],
        ["properties.configuration"] = ["ingress", "registries", "secrets", "dapr", "triggerType", "manualTriggerConfig", "scheduleTriggerConfig", "eventTriggerConfig"],
        ["properties.configuration.ingress"] = ["external", "targetPort", "exposedPort", "transport", "additionalPortMappings", "traffic"],
        ["properties.template"] = ["containers", "scale", "volumes"],
        ["container"] = ["name", "image", "env", "command", "args", "volumeMounts"]
    };

    /// <summary>The values Aspire gives every app or job.</summary>
    private static readonly Dictionary<string, string> s_defaults = new(StringComparer.Ordinal)
    {
        ["properties.configuration.activeRevisionsMode"] = "\"Single\"",
        ["properties.configuration.runtime"] = """{"dotnet":{"autoConfigureDataProtection":true}}""",
        ["properties.configuration.replicaTimeout"] = "1800",
        ["properties.template.scale.minReplicas"] = "1"
    };

    /// <summary>What Deployify decides itself, so the AppHost can't.</summary>
    private static readonly string[] s_notTakenOver =
    [
        "properties.configuration.activeRevisionsMode", "properties.configuration.runtime", "properties.template.revisionSuffix",
        "properties.configuration.replicaTimeout", "properties.configuration.replicaRetryLimit"
    ];

    /// <summary>Puts the annotation on the workloads that have customizations.</summary>
    internal static void Annotate(AspireManifest manifest, string manifestDirectory)
    {
        foreach (var (name, resource) in manifest.Resources)
        {
            if (WorkloadModule.Read(resource, manifestDirectory) is { } bicep && Parse(name, resource, bicep) is { } customization)
            {
                resource.Annotations ??= [];
                resource.Annotations[TargetSettings.Annotation(ManifestKey)] = JsonSerializer.Serialize(customization);
            }
        }
    }

    private static Customization? Parse(string name, AspireResource resource, string bicep)
    {
        JsonObject? app;
        try
        {
            var parameters = Parameters(resource);
            app = BicepReader.Resource(bicep, "Microsoft.App/containerApps", parameters) ?? BicepReader.Resource(bicep, "Microsoft.App/jobs", parameters);
        }
        catch (FormatException)
        {
            return new Customization([], ["anything it sets"]);
        }

        if (app is null)
        {
            return null;
        }

        var (container, rest, left) = (new JsonObject(), new JsonObject(), new List<string>());
        var template = app["properties"]?["template"];
        var own = (template?["containers"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => c["name"]?.ToString() == name) ?? [];

        Section(app, "", rest);
        Section(app["tags"], "tags", Child(rest, "tags"));

        var properties = Child(rest, "properties");
        Section(app["properties"], "properties", properties);
        var configuration = app["properties"]?["configuration"];
        Section(configuration, "properties.configuration", Child(properties, "configuration"));
        Section(configuration?["ingress"], "properties.configuration.ingress", Child(Child(properties, "configuration"), "ingress"));
        Section(template, "properties.template", Child(properties, "template"));
        Section(template?["scale"], "properties.template.scale", Child(Child(properties, "template"), "scale"));
        Section(own, "container", container);

        // A public endpoint is the manifest's to say; the callback can only have changed it.
        if (configuration?["ingress"]?["external"] is JsonValue external && external.TryGetValue<bool>(out var isExternal) &&
            isExternal != (resource.Bindings?.Values.Any(b => b.IsExternal) ?? false))
        {
            Child(Child(properties, "configuration"), "ingress")["external"] = isExternal;
        }

        // Lists that Aspire fills too: what it didn't put there.
        Added(own["env"], "env", "container.env", container,
            e => resource.Env?.ContainsKey(e) != true && !e.StartsWith("AZURE_", StringComparison.Ordinal));
        Added(own["volumeMounts"], "volumeMounts", "container.volumeMounts", container, v => !AspireVolume().IsMatch(v), "volumeName");
        Added(template?["volumes"], "volumes", "properties.template.volumes", Child(properties, "template"), v => !AspireVolume().IsMatch(v));
        Added(template?["containers"], "containers", "properties.template.containers", Child(properties, "template"), c => c != name);

        Prune(rest);
        return container.Count == 0 && rest.Count == 0 && left.Count == 0
            ? null
            : new Customization(new JsonObject { ["container"] = container, ["resource"] = rest }, [.. left.Order(StringComparer.Ordinal)]);

        void Section(JsonNode? from, string path, JsonObject to)
        {
            foreach (var (key, value) in from as JsonObject ?? [])
            {
                var full = path.Length == 0 ? key : $"{path}.{key}";
                if (s_generated.GetValueOrDefault(path)?.Contains(key) == true || (s_defaults.TryGetValue(full, out var usual) && value?.ToJsonString() == usual))
                {
                    continue;
                }

                Take(key, full, value, to);
            }
        }

        void Take(string key, string path, JsonNode? value, JsonObject to)
        {
            if (s_notTakenOver.Contains(path) || BicepReader.HasExpression(value) || HasBraces(value))
            {
                left.Add(path);
            }
            else
            {
                to[key] = value?.DeepClone();
            }
        }

        void Added(JsonNode? list, string key, string path, JsonObject to, Func<string, bool> added, string by = "name")
        {
            var items = (list as JsonArray ?? []).OfType<JsonObject>().Where(i => i[by]?.ToString() is { } n && n != BicepReader.Expression && added(n)).ToList();
            if (items.Count > 0)
            {
                Take(key, path, new JsonArray([.. items.Select(i => i.DeepClone())]), to);
            }
        }
    }

    /// <summary>
    /// The Bicep file's parameters that stand for a parameter of the AppHost (<c>"domain_value": "{domain.value}"</c>),
    /// which Deployify can fill in.
    /// </summary>
    private static Dictionary<string, string> Parameters(AspireResource resource)
        => resource.ExtensionData!["deployment"].TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object
            ? parameters.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && AppHostParameter().IsMatch(p.Value.GetString()!))
                .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : [];

    /// <summary>A text with braces of its own would be taken for a reference.</summary>
    private static bool HasBraces(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => HasBraces(p.Value)),
        JsonArray a => a.Any(HasBraces),
        JsonValue v => v.TryGetValue<string>(out var text) && text.Contains('{') && !AppHostParameter().IsMatch(text),
        _ => false
    };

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

    private static void Prune(JsonObject o)
    {
        foreach (var (key, value) in o.ToList())
        {
            if (value is JsonObject child)
            {
                Prune(child);
                if (child.Count == 0)
                {
                    o.Remove(key);
                }
            }
        }
    }

    [GeneratedRegex(@"^\{[A-Za-z0-9_-]+\.value\}$")]
    private static partial Regex AppHostParameter();

    /// <summary>The names Aspire gives the volumes of a container: v0, v1 and so on.</summary>
    [GeneratedRegex(@"^(v|bm)\d+$")]
    private static partial Regex AspireVolume();
}
