using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Kubernetes.Manifests;

/// <summary>
/// Lays a service's own settings (<see cref="KubernetesServiceSettings"/>) over its generated Deployment or run-once Job,
/// as a YAML tree: the typed models only know what Deployify writes itself.
/// </summary>
internal static class SettingsOverlay
{
    private static readonly string[] s_probes = ["livenessProbe", "readinessProbe", "startupProbe"];

    /// <summary>What a probe can check with, of which it has exactly one.</summary>
    private static readonly string[] s_checks = ["httpGet", "tcpSocket", "exec", "grpc"];

    /// <summary>Lists whose items have a name, or a mount's path, that tells them apart.</summary>
    private static readonly Dictionary<string, string> s_keys = new()
    {
        ["containers"] = "name", ["initContainers"] = "name", ["ports"] = "name", ["imagePullSecrets"] = "name", ["env"] = "name",
        ["volumes"] = "name", ["volumeMounts"] = "mountPath"
    };

    /// <summary>Lists whose items replace the one of the same name whole: merged, one would have two values or two sources.</summary>
    private static readonly string[] s_wholeItems = ["env", "volumes"];

    public static void Deployment(YamlMappingNode root, IReadOnlyList<KubernetesServiceSettings> layers)
    {
        foreach (var settings in layers)
        {
            Merge(root, settings.Deployment);
            Pod(root, settings, settings.Container);
        }
    }

    /// <summary>A run has no Deployment of its own, and nothing that asks it whether it is healthy.</summary>
    public static void Job(YamlMappingNode root, IReadOnlyList<KubernetesServiceSettings> layers)
    {
        foreach (var settings in layers)
        {
            var container = settings.Container.DeepClone().AsObject();
            foreach (var probe in s_probes)
            {
                container.Remove(probe);
            }

            Pod(root, settings, container);
        }
    }

    /// <summary>The container's <c>resources</c> with what the settings add to CPU and memory, such as GPUs.</summary>
    public static void Resources(YamlMappingNode resources, IReadOnlyList<KubernetesServiceSettings> layers)
    {
        foreach (var own in layers.Select(l => l.Container["resources"]).OfType<JsonObject>())
        {
            Merge(resources, own);
        }
    }

    /// <summary>Writes every quantity quoted, as Helm's values are.</summary>
    public static void QuoteScalars(YamlMappingNode node)
    {
        foreach (var child in node.Children.Values)
        {
            if (child is YamlMappingNode map)
            {
                QuoteScalars(map);
            }
            else if (child is YamlScalarNode scalar)
            {
                scalar.Style = ScalarStyle.DoubleQuoted;
            }
        }
    }

    private static void Pod(YamlMappingNode root, KubernetesServiceSettings settings, JsonObject container)
    {
        var template = Map(Map(root, "spec"), "template");
        Merge(template, new JsonObject
        {
            ["metadata"] = new JsonObject { ["labels"] = Texts(settings.PodLabels), ["annotations"] = Texts(settings.PodAnnotations) }
        });
        var pod = Map(template, "spec");
        // The service's own container is always the first: a sidecar is added after it.
        Merge((YamlMappingNode)((YamlSequenceNode)pod.Children[new YamlScalarNode("containers")]).Children[0], container);
        Merge(pod, settings.Pod);
    }

    private static JsonObject Texts(Dictionary<string, string> texts)
        => new(texts.Select(t => KeyValuePair.Create<string, JsonNode?>(t.Key, t.Value)));

    /// <summary>
    /// Objects merge, and the lists in <see cref="s_keys"/> merge by it, so what Deployify generated stays. An <c>envFrom</c> is
    /// added to, since the service reads its configuration through it. Anything else is replaced; null removes. Empty
    /// objects change nothing, except where there is nothing yet (<c>emptyDir: {}</c>).
    /// </summary>
    private static void Merge(YamlMappingNode target, JsonObject over)
    {
        foreach (var (name, value) in over)
        {
            var key = new YamlScalarNode(name);
            target.Children.TryGetValue(key, out var current);
            switch (value)
            {
                case null:
                    target.Children.Remove(key);
                    break;
                case JsonObject o when current is YamlMappingNode existing:
                    if (s_probes.Contains(name) && s_checks.Any(o.ContainsKey))
                    {
                        foreach (var check in s_checks.Where(c => !o.ContainsKey(c)))
                        {
                            existing.Children.Remove(new YamlScalarNode(check));
                        }
                    }

                    Merge(existing, o);
                    break;
                case JsonObject { Count: 0 } when name is "labels" or "annotations" or "resources" or "requests" or "limits":
                    break;
                case JsonArray items when name == "envFrom" && current is YamlSequenceNode existing:
                    foreach (var item in items)
                    {
                        existing.Add(Node(item));
                    }

                    break;
                case JsonArray items when current is YamlSequenceNode existing && s_keys.TryGetValue(name, out var id) &&
                                          items.All(i => (i as JsonObject)?[id] is not null):
                    foreach (var item in items.Select(i => i!.AsObject()))
                    {
                        var same = existing.Children.OfType<YamlMappingNode>().FirstOrDefault(e => Scalar(e, id) == item[id]!.ToString());
                        if (same is null)
                        {
                            existing.Add(Node(item));
                        }
                        else if (s_wholeItems.Contains(name))
                        {
                            existing.Children[existing.Children.IndexOf(same)] = Node(item);
                        }
                        else
                        {
                            Merge(same, item);
                        }
                    }

                    break;
                default:
                    target.Children[key] = Node(value);
                    target.Style = MappingStyle.Block; // an empty one was read as {}
                    break;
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
                return new YamlScalarNode(v.ToString()) { Style = ScalarStyle.DoubleQuoted };
            default: // a number, true, false or null, which JSON and YAML write the same
                return new YamlScalarNode(value?.ToJsonString() ?? "null") { Style = ScalarStyle.Plain };
        }
    }

    private static string? Scalar(YamlMappingNode node, string key)
        => node.Children.TryGetValue(new YamlScalarNode(key), out var child) ? (child as YamlScalarNode)?.Value : null;

    private static YamlMappingNode Map(YamlMappingNode node, string key) => (YamlMappingNode)node.Children[new YamlScalarNode(key)];
}
