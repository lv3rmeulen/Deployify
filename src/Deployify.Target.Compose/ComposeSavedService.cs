using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Compose;

/// <summary>
/// One deployed service as Compose resolved it, in a compose file of its own, so a rollback can bring it back whole. The generated
/// compose files can't do that: plan overwrites them with the next version before the rollout starts. The file is kept in
/// <c>.deployify-rollback</c> next to them, named after the configuration hash in the container's labels, and is readable by its
/// owner only, since it holds the service's secrets.
/// </summary>
internal static class ComposeSavedService
{
    public const string FolderName = ".deployify-rollback";

    /// <summary>How many deployed versions of a service are kept.</summary>
    public const int Kept = 5;

    /// <summary>JSON is valid YAML, and with only the escapes both have in common.</summary>
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// The output directory of the compose files a container was created from, as its label has them. A container that a rollback
    /// brought back was created from a saved file, which is one folder down.
    /// </summary>
    public static string OutputDirectory(string configFiles)
    {
        var dir = Path.GetDirectoryName(Split(configFiles)[0])!;
        return Path.GetFileName(dir) == FolderName ? Path.GetDirectoryName(dir)! : dir;
    }

    public static List<string> Split(string configFiles)
        => [.. configFiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    public static string PathOf(string outputDirectory, string service, string configHash)
        => Path.Combine(outputDirectory, FolderName, $"{service}.{(configHash.Length > 12 ? configHash[..12] : configHash)}.yml");

    /// <summary>
    /// The service, its Dapr sidecar and what they use, from the output of <c>docker compose config --format json</c>. In it paths are
    /// absolute, env files are read and <c>${…}</c> is filled in, so it doesn't depend on any other file Deployify writes. Null when
    /// the output doesn't have the service.
    /// </summary>
    public static string? Extract(string configJson, string service, string sidecar)
    {
        var project = JsonNode.Parse(configJson) as JsonObject;
        if (project?["services"] is not JsonObject all || all[service] is not JsonObject)
        {
            return null;
        }

        var services = new JsonObject();
        foreach (var name in new[] { service, sidecar })
        {
            if (all[name]?.DeepClone() is JsonObject definition)
            {
                // The services it waits for aren't in this file, and a rollback doesn't touch them.
                definition.Remove("depends_on");
                services[name] = definition;
            }
        }

        var result = new JsonObject { ["services"] = services };
        foreach (var section in new[] { "networks", "volumes" })
        {
            if (project[section] is { } value)
            {
                result[section] = value.DeepClone();
            }
        }

        // Only its own: they can hold the secrets of other services.
        foreach (var section in new[] { "configs", "secrets" })
        {
            var used = services.SelectMany(s => s.Value![section] as JsonArray ?? [])
                .Select(e => e is JsonObject o ? o["source"]?.GetValue<string>() : e?.GetValue<string>())
                .ToHashSet();
            if (project[section] is JsonObject defined && used.Count > 0)
            {
                result[section] = new JsonObject(defined.Where(d => used.Contains(d.Key)).Select(d => KeyValuePair.Create(d.Key, d.Value?.DeepClone())));
            }
        }

        return result.ToJsonString(s_json);
    }

    /// <summary>Whether the saved file has the service named <paramref name="name"/>.</summary>
    public static async Task<bool> HasServiceAsync(string path, string name, CancellationToken ct)
        => JsonNode.Parse(await File.ReadAllTextAsync(path, ct))?["services"]?[name] is not null;

    /// <summary>Writes the file, and removes the oldest ones of the service.</summary>
    public static async Task WriteAsync(string path, string service, string content, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        await ComposeFileGenerator.WriteSecretFileAsync(path, content, ct);
        foreach (var old in new DirectoryInfo(dir).GetFiles($"{service}.*.yml").OrderByDescending(f => f.LastWriteTimeUtc).Skip(Kept))
        {
            old.Delete();
        }
    }
}
