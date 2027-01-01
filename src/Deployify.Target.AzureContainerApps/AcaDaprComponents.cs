using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Models;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.AzureContainerApps;

/// <summary>One metadata entry of a Dapr component: a value, or the name of a secret in the component's secret store.</summary>
public sealed record AcaDaprMetadata(string Name, string? Value, string? SecretRef);

/// <summary>
/// A Dapr component in Container Apps' form, where it belongs to the Container Apps environment.
/// </summary>
/// <param name="Scopes">The Dapr app IDs that load it. Empty: every app in the Container Apps environment.</param>
public sealed record AcaDaprComponent(
    string Name, string Type, string? Version, string? InitTimeout, bool IgnoreErrors, string? SecretStore,
    IReadOnlyList<AcaDaprMetadata> Metadata, IReadOnlyList<string> Scopes)
{
    /// <summary>The live component keeps secrets of its own, which Deployify never writes.</summary>
    public bool HasOwnSecrets { get; init; }

    /// <summary>What <c>az containerapp env dapr-component set --yaml</c> reads (JSON is YAML).</summary>
    public string ToJson()
    {
        var spec = new Dictionary<string, object> { ["componentType"] = Type, ["ignoreErrors"] = IgnoreErrors };
        if (Version is not null)
        {
            spec["version"] = Version;
        }

        if (InitTimeout is not null)
        {
            spec["initTimeout"] = InitTimeout;
        }

        if (SecretStore is not null)
        {
            spec["secretStoreComponent"] = SecretStore;
        }

        spec["metadata"] = Metadata.Select(m => m.SecretRef is null
            ? new Dictionary<string, string> { ["name"] = m.Name, ["value"] = m.Value ?? "" }
            : new Dictionary<string, string> { ["name"] = m.Name, ["secretRef"] = m.SecretRef }).ToArray();
        if (Scopes.Count > 0)
        {
            spec["scopes"] = Scopes;
        }

        return JsonSerializer.Serialize(spec, s_indented);
    }

    /// <summary>
    /// Whether <paramref name="live"/> is the same component, whoever it is scoped to. An init timeout the
    /// file doesn't set isn't compared, since Azure may report its default.
    /// </summary>
    public bool SameDefinition(AcaDaprComponent live)
        => !live.HasOwnSecrets && Type == live.Type && (Version ?? "") == (live.Version ?? "") && IgnoreErrors == live.IgnoreErrors &&
           (InitTimeout is null || InitTimeout == live.InitTimeout) && (SecretStore ?? "") == (live.SecretStore ?? "") &&
           Sorted(Metadata).SequenceEqual(Sorted(live.Metadata));

    private static IEnumerable<(string, string, string)> Sorted(IReadOnlyList<AcaDaprMetadata> metadata)
        => metadata.Select(m => (m.Name, m.Value ?? "", m.SecretRef ?? "")).Order();

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };
}

/// <summary>
/// The Dapr components of <c>dapr.componentsPath</c>: a folder of ordinary Dapr component files
/// (<c>kind: Component</c>), turned into Container Apps' own form.
/// </summary>
public static class AcaDaprComponents
{
    // Container Apps doesn't support these: there is no cluster, and no file system or environment to read from.
    private static readonly HashSet<string> s_unsupportedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "secretstores.kubernetes", "secretstores.local.env", "secretstores.local.file"
    };

    /// <summary>
    /// Reads the folder; secret stores come first, since other components refer to them. Empty without a
    /// <c>componentsPath</c> or without a Dapr app. Throws <see cref="InvalidOperationException"/> for a folder
    /// that doesn't exist or a component Container Apps can't have.
    /// </summary>
    /// <param name="appIds">The Dapr app IDs of this environment: a component without scopes is scoped to them.</param>
    /// <param name="warn">Told about documents that are left out.</param>
    public static IReadOnlyList<AcaDaprComponent> Load(
        EnvironmentConfig config, AcaTargetConfig aca, IReadOnlyList<string> appIds, Action<string>? warn = null)
    {
        if (string.IsNullOrWhiteSpace(config.Dapr.ComponentsPath) || appIds.Count == 0)
        {
            return [];
        }

        var path = config.Dapr.ComponentsPath;
        var folder = Path.GetFullPath(Path.Combine(config.StateDirectory ?? Directory.GetCurrentDirectory(), path));
        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException(
                $"The Dapr components folder '{path}' ({folder}) doesn't exist. On Azure Container Apps, dapr.componentsPath is a folder " +
                "on the machine that runs Deployify, next to deployify-state.json; its components are created in the Container Apps environment.");
        }

        var components = new List<AcaDaprComponent>();
        foreach (var file in Directory.GetFiles(folder)
                     .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                     .Order(StringComparer.Ordinal))
        {
            var fileName = Path.GetFileName(file);
            var yaml = new YamlStream();
            try
            {
                using var reader = new StreamReader(file);
                yaml.Load(reader);
            }
            catch (YamlDotNet.Core.YamlException ex)
            {
                throw new InvalidOperationException($"The Dapr component file '{fileName}' isn't valid YAML: {ex.Message}", ex);
            }

            foreach (var root in yaml.Documents.Select(d => d.RootNode).OfType<YamlMappingNode>())
            {
                if (Text(root, "kind") is var kind && kind != "Component")
                {
                    if (kind is null)
                    {
                        throw new InvalidOperationException(
                            $"'{fileName}' in the Dapr components folder has no 'kind'. Deployify reads ordinary Dapr component files " +
                            "(kind: Component) and converts them to Container Apps' format.");
                    }

                    warn?.Invoke($"'{fileName}' has a Dapr {kind}, which Container Apps can't have from a file; it is left out.");
                    continue;
                }

                var component = Read(root, fileName, aca, appIds);
                if (components.Any(c => c.Name == component.Name))
                {
                    throw new InvalidOperationException($"The Dapr components folder has more than one component named '{component.Name}'.");
                }

                components.Add(component);
            }
        }

        return [.. components.OrderBy(c => c.Type.StartsWith("secretstores.", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(c => c.Name, StringComparer.Ordinal)];
    }

    private static AcaDaprComponent Read(YamlMappingNode root, string file, AcaTargetConfig aca, IReadOnlyList<string> appIds)
    {
        var name = Text(Map(root, "metadata"), "name");
        var spec = Map(root, "spec");
        if (string.IsNullOrWhiteSpace(name) || Text(spec, "type") is not { Length: > 0 } type)
        {
            throw new InvalidOperationException($"The Dapr component in '{file}' needs metadata.name and spec.type.");
        }

        if (s_unsupportedTypes.Contains(type))
        {
            throw new InvalidOperationException(
                $"Dapr component '{name}' ({file}) is a {type}, which Container Apps doesn't support. Use a secret store it does, such as " +
                "secretstores.azure.keyvault.");
        }

        var store = Text(Map(root, "auth"), "secretStore");
        var metadata = new List<AcaDaprMetadata>();
        foreach (var entry in Items(spec, "metadata").OfType<YamlMappingNode>())
        {
            var key = Text(entry, "name") ?? "";
            if (Map(entry, "secretKeyRef") is not { } reference)
            {
                if (Map(entry, "envRef") is not null || entry.Children.ContainsKey(new YamlScalarNode("envRef")))
                {
                    throw new InvalidOperationException(
                        $"Dapr component '{name}' ({file}) reads '{key}' from an environment variable (envRef), which Container Apps doesn't support.");
                }

                metadata.Add(new AcaDaprMetadata(key, Text(entry, "value") ?? "", null));
                continue;
            }

            if (string.IsNullOrWhiteSpace(store) || string.Equals(store, "kubernetes", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Dapr component '{name}' ({file}) reads '{key}' from a secret but names no secret store Container Apps has. Add a secret " +
                    "store component, such as secretstores.azure.keyvault, and name it in auth.secretStore.");
            }

            var secret = Text(reference, "name");
            var secretKey = Text(reference, "key");
            if (string.IsNullOrWhiteSpace(secret) || (!string.IsNullOrEmpty(secretKey) && secretKey != secret))
            {
                throw new InvalidOperationException(
                    $"Dapr component '{name}' ({file}) reads '{key}' from key '{secretKey}' of secret '{secret}'. Container Apps only refers to a " +
                    "secret by its name, so name and key must be the same.");
            }

            metadata.Add(new AcaDaprMetadata(key, null, secret));
        }

        var scopes = Items(root, "scopes").OfType<YamlScalarNode>().Select(s => s.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => AcaNames.App(aca.AppPrefix, s!)).ToList();

        return new AcaDaprComponent(
            name, type, Text(spec, "version"), Text(spec, "initTimeout"),
            string.Equals(Text(spec, "ignoreErrors"), "true", StringComparison.OrdinalIgnoreCase), store, metadata,
            [.. (scopes.Count > 0 ? scopes : appIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
    }

    /// <summary>The components in the answer of <c>az containerapp env dapr-component list</c>.</summary>
    public static IReadOnlyList<AcaDaprComponent> ParseList(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("az containerapp env dapr-component list did not return a list.");
        }

        var result = new List<AcaDaprComponent>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var p = item.TryGetProperty("properties", out var props) ? props : default;
            result.Add(new AcaDaprComponent(
                AcaJson.Str(item, "name") ?? "", AcaJson.Str(p, "componentType") ?? "", AcaJson.Str(p, "version"), AcaJson.Str(p, "initTimeout"),
                p.ValueKind == JsonValueKind.Object && p.TryGetProperty("ignoreErrors", out var ignore) && ignore.ValueKind == JsonValueKind.True,
                AcaJson.Str(p, "secretStoreComponent"),
                [.. Array(p, "metadata").Select(m => new AcaDaprMetadata(
                    AcaJson.Str(m, "name") ?? "", AcaJson.Str(m, "value"), AcaJson.Str(m, "secretRef") is { Length: > 0 } s ? s : null))],
                [.. Array(p, "scopes").Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!)])
            {
                HasOwnSecrets = Array(p, "secrets").Any()
            });
        }

        return result;
    }

    /// <summary>
    /// What to deploy for <paramref name="wanted"/> when <paramref name="live"/> exists; null when nothing has to
    /// change. Component names are unique in a Container Apps environment, which other Deployify environments may
    /// share: app IDs that aren't this environment's keep their access. An environment with an
    /// <see cref="AcaTargetConfig.AppPrefix"/> (a PR environment) can join a component but not change it under
    /// the others, which throws. <paramref name="others"/> are the app IDs a change also reaches; <c>*</c> for all.
    /// </summary>
    public static AcaDaprComponent? Merge(
        AcaDaprComponent wanted, AcaDaprComponent live, AcaTargetConfig aca, IReadOnlyList<string> appIds, out IReadOnlyList<string> others)
    {
        var prefix = string.IsNullOrWhiteSpace(aca.AppPrefix) ? null : AcaNames.App(aca.AppPrefix, "") + "-";
        var everyone = live.Scopes.Count == 0;
        var foreign = live.Scopes
            .Where(s => !appIds.Contains(s) && !wanted.Scopes.Contains(s) && (prefix is null || !s.StartsWith(prefix, StringComparison.Ordinal)))
            .ToList();
        var same = wanted.SameDefinition(live);
        others = same ? [] : everyone ? ["*"] : foreign;
        if (others.Count > 0 && prefix is not null)
        {
            throw new InvalidOperationException(
                $"Dapr component '{wanted.Name}' in Container Apps environment '{aca.EnvironmentName}' differs from this environment's file, and " +
                $"{(everyone ? "every app there uses it" : $"apps outside this environment use it ({string.Join(", ", foreign)})")}. Deploying it would " +
                "change it for them. Give the component the same settings, or this environment its own aca.environmentName.");
        }

        if (everyone)
        {
            // It loads for every app already, and scoping it now would take it away from some.
            return same ? null : wanted with { Scopes = [] };
        }

        var scopes = wanted.Scopes.Concat(foreign).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return same && scopes.SequenceEqual(live.Scopes.Order(StringComparer.Ordinal)) ? null : wanted with { Scopes = scopes };
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

    private static YamlNode? Node(YamlMappingNode? map, string key)
        => map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? node : null;

    private static YamlMappingNode? Map(YamlMappingNode? map, string key) => Node(map, key) as YamlMappingNode;

    private static IEnumerable<YamlNode> Items(YamlMappingNode? map, string key) => Node(map, key) is YamlSequenceNode s ? s.Children : [];

    private static string? Text(YamlMappingNode? map, string key) => (Node(map, key) as YamlScalarNode)?.Value;
}
