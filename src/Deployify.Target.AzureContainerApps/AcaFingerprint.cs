using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The two hashes diff compares, kept as tags on each app:
/// <list type="bullet">
/// <item><see cref="SpecTag"/>: the spec Deployify deployed, so a changed manifest or setting shows as a change.</item>
/// <item><see cref="LiveTag"/>: the app as Azure reported it right after that deploy, so a change made
/// outside Deployify (the portal, <c>az</c>) shows as one too. Both sides come from Azure, so how Azure
/// spells a value (<c>0.25</c> or <c>"0.25"</c>, <c>Http</c> or <c>http</c>) never looks like a change.</item>
/// </list>
/// Neither holds a secret value: inline secret values are left out of the spec hash, and Azure never
/// returns them.
/// </summary>
public static class AcaFingerprint
{
    public const string SpecTag = "deployify-spec";
    public const string LiveTag = "deployify-live";

    /// <summary>Spec tag of an app a rollback put back on an earlier revision: never the current spec.</summary>
    public const string RolledBack = "rolled-back";

    /// <summary>Hash of a generated app spec (its JSON text), without the values of inline secrets.</summary>
    public static string Spec(string specJson)
    {
        var root = JsonNode.Parse(specJson)!;
        if (root["properties"]?["configuration"]?["secrets"] is JsonArray secrets)
        {
            foreach (var secret in secrets.OfType<JsonObject>().Where(s => s.ContainsKey("value")))
            {
                secret["value"] = "";
            }
        }

        // Traffic is moved by rollouts and pinned by a candidate's spec; it isn't part of what's deployed.
        if (root["properties"]?["configuration"]?["ingress"] is JsonObject ingress)
        {
            ingress.Remove("traffic");
        }

        return Hash(Canonical(root));
    }

    /// <summary>
    /// Hash of what an app runs, from <c>az containerapp show</c> or one entry of <c>list</c>: its
    /// containers, scale, ingress (without traffic), secret references, registries, Dapr and revision mode.
    /// </summary>
    public static string Live(JsonElement app)
    {
        var props = app.TryGetProperty("properties", out var p) ? p : default;
        var template = Get(props, "template");
        var configuration = Get(props, "configuration");
        var ingress = Get(configuration, "ingress");

        var live = new JsonObject
        {
            ["containers"] = new JsonArray([.. Array(template, "containers").Select(c => (JsonNode)new JsonObject
            {
                ["name"] = Str(c, "name"),
                ["image"] = Str(c, "image"),
                ["command"] = Node(c, "command"),
                ["args"] = Node(c, "args"),
                ["env"] = new JsonArray([.. Array(c, "env").OrderBy(e => Str(e, "name"), StringComparer.Ordinal).Select(e => (JsonNode)new JsonObject
                {
                    ["name"] = Str(e, "name"), ["value"] = Str(e, "value"), ["secretRef"] = Str(e, "secretRef")
                })]),
                ["cpu"] = Num(Get(c, "resources"), "cpu"),
                ["memory"] = Str(Get(c, "resources"), "memory"),
                ["probes"] = Node(c, "probes"),
                ["volumeMounts"] = Node(c, "volumeMounts")
            })]),
            ["volumes"] = Node(template, "volumes"),
            ["minReplicas"] = Num(Get(template, "scale"), "minReplicas"),
            ["maxReplicas"] = Num(Get(template, "scale"), "maxReplicas"),
            ["scaleRules"] = Node(Get(template, "scale"), "rules"),
            ["ingress"] = ingress.ValueKind != JsonValueKind.Object ? null : new JsonObject
            {
                ["external"] = Node(ingress, "external"),
                ["targetPort"] = Num(ingress, "targetPort"),
                ["exposedPort"] = Num(ingress, "exposedPort"),
                ["transport"] = Str(ingress, "transport"),
                ["allowInsecure"] = Node(ingress, "allowInsecure"),
                ["additionalPortMappings"] = Node(ingress, "additionalPortMappings")
            },
            ["secrets"] = new JsonArray([.. Array(configuration, "secrets").OrderBy(s => Str(s, "name"), StringComparer.Ordinal).Select(s => (JsonNode)new JsonObject
            {
                ["name"] = Str(s, "name"), ["keyVaultUrl"] = Str(s, "keyVaultUrl"), ["identity"] = Str(s, "identity")
            })]),
            ["registries"] = new JsonArray([.. Array(configuration, "registries").Select(r => (JsonNode)new JsonObject
            {
                ["server"] = Str(r, "server"), ["identity"] = Str(r, "identity"), ["username"] = Str(r, "username")
            })]),
            ["dapr"] = Node(configuration, "dapr"),
            ["activeRevisionsMode"] = Str(configuration, "activeRevisionsMode")
        };
        return Hash(Canonical(live));
    }

    private static JsonElement Get(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
        => Get(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];

    private static string? Str(JsonElement e, string name)
        => Get(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static double? Num(JsonElement e, string name)
        => Get(e, name) switch
        {
            { ValueKind: JsonValueKind.Number } v => v.GetDouble(),
            { ValueKind: JsonValueKind.String } v when double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
            _ => null
        };

    private static JsonNode? Node(JsonElement e, string name)
        => Get(e, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } v ? JsonNode.Parse(v.GetRawText()) : null;

    /// <summary>JSON with object keys in order, so equal content always hashes the same.</summary>
    private static string Canonical(JsonNode? node)
    {
        static JsonNode? Sort(JsonNode? n) => n switch
        {
            JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => KeyValuePair.Create(kv.Key, Sort(kv.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Sort)]),
            null => null,
            _ => n.DeepClone()
        };

        return Sort(node)?.ToJsonString() ?? "null";
    }

    private static string Hash(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();
}
