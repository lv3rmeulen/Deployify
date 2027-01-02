using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Compose;

/// <summary>
/// Lays a service's own settings (<see cref="ComposeServiceSettings"/>) over its generated definition, as a YAML tree:
/// the typed models only know what Deployify writes itself.
/// </summary>
internal static class ComposeSettingsOverlay
{
    /// <summary>What a run-once job can't have: it runs once, and nothing asks it whether it is healthy.</summary>
    private static readonly string[] s_notForJobs = ["restart", "healthcheck", "deploy"];

    /// <summary>Lays the settings of each service over its definition under <c>services</c>.</summary>
    public static void Apply(YamlMappingNode root, IReadOnlyDictionary<string, ComposeServiceDefinition> services)
    {
        var all = (YamlMappingNode)root.Children[new YamlScalarNode("services")];
        foreach (var (name, service) in services)
        {
            var node = (YamlMappingNode)all.Children[new YamlScalarNode(name)];
            foreach (var settings in service.Settings)
            {
                var fields = settings.DeepClone().AsObject();
                if (service.IsJob)
                {
                    foreach (var field in s_notForJobs)
                    {
                        fields.Remove(field);
                    }
                }

                if (fields.TryGetPropertyValue("networks", out var networks))
                {
                    fields.Remove("networks");
                    Networks(node, networks);
                }

                Merge(node, fields);
            }
        }
    }

    /// <summary>The networks the settings add to the project's own. They exist already: another project, such as a reverse proxy's, made them.</summary>
    public static IEnumerable<string> ExtraNetworks(IEnumerable<ComposeServiceDefinition> services)
        => services.SelectMany(s => s.Settings).SelectMany(s => s["networks"] switch
            {
                JsonObject o => o.Select(n => n.Key),
                JsonArray a => a.Select(n => n?.ToString() ?? ""),
                _ => []
            })
            .Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>Adds networks to the project's, which the other services need. With settings for one (aliases), all take the long form.</summary>
    private static void Networks(YamlMappingNode service, JsonNode? networks)
    {
        var key = new YamlScalarNode("networks");
        var current = service.Children[key];
        if (networks is JsonArray names && current is YamlSequenceNode list)
        {
            foreach (var name in names.Select(n => n?.ToString() ?? "").Where(n => !list.Children.OfType<YamlScalarNode>().Any(c => c.Value == n)))
            {
                list.Add(Text(name));
            }

            return;
        }

        if (current is YamlSequenceNode generated)
        {
            var map = new YamlMappingNode();
            foreach (var name in generated)
            {
                map.Add(name, new YamlMappingNode());
            }

            service.Children[key] = current = map;
        }

        var added = networks as JsonObject ??
                    new JsonObject((networks as JsonArray ?? []).Select(n => KeyValuePair.Create<string, JsonNode?>(n?.ToString() ?? "", new JsonObject())));
        // No settings (null, as in a compose file) still means the network is joined.
        Merge((YamlMappingNode)current, new JsonObject(added.Select(n => KeyValuePair.Create<string, JsonNode?>(n.Key, n.Value?.DeepClone() ?? new JsonObject()))));
    }

    /// <summary>Objects merge, null removes, and anything else replaces.</summary>
    private static void Merge(YamlMappingNode target, JsonObject over)
    {
        foreach (var (name, value) in over)
        {
            var key = new YamlScalarNode(name);
            if (value is null)
            {
                target.Children.Remove(key);
            }
            else if (value is JsonObject o && target.Children.TryGetValue(key, out var current) && current is YamlMappingNode existing)
            {
                Merge(existing, o);
            }
            else
            {
                target.Children[key] = Node(value);
                target.Style = MappingStyle.Block; // an empty one was read as {}
            }
        }
    }

    private static YamlNode Node(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject o:
                var map = new YamlMappingNode();
                foreach (var (name, item) in o.Where(p => p.Value is not null))
                {
                    map.Add(new YamlScalarNode(name), Node(item));
                }

                return map;
            case JsonArray a:
                return new YamlSequenceNode(a.Select(Node));
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                return Text(v.ToString());
            default: // a number, true, false or null, which JSON and YAML write the same
                return new YamlScalarNode(value?.ToJsonString() ?? "null") { Style = ScalarStyle.Plain };
        }
    }

    private static YamlScalarNode Text(string text) => new(text) { Style = ScalarStyle.DoubleQuoted };
}
