using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Deployify.Tests.Shared;

/// <summary>
/// Writes a JSON job file as the HCL a person would write for the same job. The names come from Nomad's
/// job specification, not from the JSON, so when Nomad reads both as the same job
/// (<see cref="NomadEquivalence"/>), the generator's JSON means what it should. A field it doesn't know
/// is an error: look up its HCL name and add it here.
/// </summary>
internal static class NomadHcl
{
    /// <summary>JSON fields that are HCL attributes, whichever block they are in.</summary>
    private static readonly Dictionary<string, string> s_attributes = new(StringComparer.Ordinal)
    {
        ["AddressMode"] = "address_mode", ["AutoRevert"] = "auto_revert", ["ChangeMode"] = "change_mode", ["Count"] = "count",
        ["CPU"] = "cpu", ["Datacenters"] = "datacenters", ["DestinationName"] = "destination_name", ["DestPath"] = "destination",
        ["Driver"] = "driver", ["EmbeddedTmpl"] = "data", ["Env"] = "env", ["Envvars"] = "env", ["Expose"] = "expose",
        ["GetterSource"] = "source", ["Hook"] = "hook", ["LeftDelim"] = "left_delimiter", ["Limit"] = "limit",
        ["LocalBindPort"] = "local_bind_port", ["MemoryMB"] = "memory", ["Meta"] = "meta", ["Mode"] = "mode", ["Name"] = "name",
        ["Namespace"] = "namespace", ["Path"] = "path", ["Port"] = "port", ["PortLabel"] = "port", ["Protocol"] = "protocol",
        ["Provider"] = "provider", ["RelativeDest"] = "destination", ["RightDelim"] = "right_delimiter", ["Sidecar"] = "sidecar",
        ["Tags"] = "tags", ["To"] = "to", ["Type"] = "type", ["Value"] = "static"
    };

    /// <summary>JSON fields in nanoseconds that are durations in HCL.</summary>
    private static readonly Dictionary<string, string> s_durations = new(StringComparer.Ordinal)
    {
        ["Grace"] = "grace", ["HealthyDeadline"] = "healthy_deadline", ["Interval"] = "interval",
        ["MinHealthyTime"] = "min_healthy_time", ["ProgressDeadline"] = "progress_deadline", ["Timeout"] = "timeout"
    };

    /// <summary>JSON fields that are HCL blocks (one per item of a list), with the field that is the block's label.</summary>
    private static readonly Dictionary<string, (string Block, string? Label)> s_blocks = new(StringComparer.Ordinal)
    {
        ["Artifacts"] = ("artifact", null), ["CheckRestart"] = ("check_restart", null), ["Checks"] = ("check", null),
        ["Connect"] = ("connect", null), ["DynamicPorts"] = ("port", "Label"), ["Gateway"] = ("gateway", null),
        ["Ingress"] = ("ingress", null), ["Lifecycle"] = ("lifecycle", null), ["Listeners"] = ("listener", null),
        ["Networks"] = ("network", null), ["Proxy"] = ("proxy", null), ["ReservedPorts"] = ("port", "Label"),
        ["Resources"] = ("resources", null), ["Secrets"] = ("secret", "Name"), ["Services"] = ("service", null),
        ["SidecarService"] = ("sidecar_service", null), ["TaskGroups"] = ("group", "Name"), ["Tasks"] = ("task", "Name"),
        ["Templates"] = ("template", null), ["Update"] = ("update", null), ["Upstreams"] = ("upstreams", null)
    };

    /// <summary>JSON fields that are HCL blocks whose content has names of its own, such as a driver's config.</summary>
    private static readonly Dictionary<string, string> s_freeBlocks = new(StringComparer.Ordinal)
    {
        ["Config"] = "config", ["GetterOptions"] = "options"
    };

    /// <summary>The HCL files (<c>api.job.hcl</c>) for JSON job files (<c>api.nomad.json</c>).</summary>
    public static Dictionary<string, string> FromJsonFiles(IReadOnlyDictionary<string, string> files)
        => files.ToDictionary(f => f.Key.Replace(".nomad.json", ".job.hcl", StringComparison.Ordinal), f => FromJson(f.Value), StringComparer.Ordinal);

    public static string FromJson(string json)
    {
        var job = JsonNode.Parse(json)!["Job"]!.AsObject();
        var id = (string)job["ID"]!;
        if ((string?)job["Name"] != id)
        {
            throw new NotSupportedException("A job whose name isn't its ID.");
        }

        var sb = new StringBuilder("job ").Append(Quote(id)).Append(" {\n");
        Fields(sb, job, 1, "ID", "Name");
        return sb.Append("}\n").ToString();
    }

    private static void Fields(StringBuilder sb, JsonObject fields, int depth, params string?[] skip)
    {
        foreach (var (key, value) in fields)
        {
            if (value is null || skip.Contains(key))
            {
                continue;
            }

            if (s_attributes.TryGetValue(key, out var name))
            {
                Line(sb, depth, $"{name} = {Value(value, depth)}");
            }
            else if (s_durations.TryGetValue(key, out name))
            {
                Line(sb, depth, $"{name} = {Quote(Duration((long)value))}");
            }
            else if (s_blocks.TryGetValue(key, out var block))
            {
                foreach (var item in Items(value))
                {
                    var label = block.Label is null ? "" : " " + Quote((string)item[block.Label]!);
                    Line(sb, depth, $"{block.Block}{label} {{");
                    Fields(sb, item, depth + 1, block.Label);
                    Line(sb, depth, "}");
                }
            }
            else if (s_freeBlocks.TryGetValue(key, out name))
            {
                FreeBlock(sb, name, value.AsObject(), depth);
            }
            else
            {
                throw new NotSupportedException($"{nameof(NomadHcl)} doesn't know the job field '{value.GetPath()}'.");
            }
        }
    }

    private static void FreeBlock(StringBuilder sb, string name, JsonObject content, int depth)
    {
        Line(sb, depth, $"{name} {{");
        foreach (var (key, value) in content)
        {
            // A list of objects is a repeated block, such as Docker's auth.
            if (value is JsonArray { Count: > 0 } list && list[0] is JsonObject)
            {
                foreach (var item in Items(value))
                {
                    FreeBlock(sb, key, item, depth + 1);
                }
            }
            else if (value is not null)
            {
                Line(sb, depth + 1, $"{key} = {Value(value, depth + 1)}");
            }
        }

        Line(sb, depth, "}");
    }

    private static IEnumerable<JsonObject> Items(JsonNode value)
        => value is JsonArray list ? list.Select(i => i!.AsObject()) : [value.AsObject()];

    private static string Value(JsonNode value, int depth) => value switch
    {
        JsonObject map => "{\n" + string.Concat(map.Select(kv => $"{Indent(depth + 1)}{Quote(kv.Key)} = {Value(kv.Value!, depth + 1)}\n")) + Indent(depth) + "}",
        JsonArray list => "[" + string.Join(", ", list.Select(i => Value(i!, depth))) + "]",
        _ => value.GetValueKind() == JsonValueKind.String ? Quote((string)value!) : value.ToJsonString()
    };

    /// <summary>An HCL string: <c>${</c> and <c>%{</c> would start an HCL expression, so they are doubled.</summary>
    private static string Quote(string text) => "\"" + text
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("${", "$${", StringComparison.Ordinal)
        .Replace("%{", "%%{", StringComparison.Ordinal) + "\"";

    private static string Duration(long ns)
    {
        var (unit, name) = new[] { (60_000_000_000L, "m"), (1_000_000_000L, "s"), (1_000_000L, "ms"), (1L, "ns") }.First(u => ns % u.Item1 == 0);
        return (ns / unit).ToString(CultureInfo.InvariantCulture) + name;
    }

    private static string Indent(int depth) => new(' ', depth * 2);

    private static void Line(StringBuilder sb, int depth, string text) => sb.Append(Indent(depth)).Append(text).Append('\n');
}
