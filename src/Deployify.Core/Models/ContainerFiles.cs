using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Deployify.Core.Deployments;
using Deployify.Core.Expressions;
using Deployify.Core.Jobs;

namespace Deployify.Core.Models;

/// <summary>A text file the AppHost puts in a container with <c>WithContainerFiles</c>.</summary>
public sealed class ContainerFileEntry
{
    /// <summary>Where the container sees it, e.g. <c>/etc/nginx/nginx.conf</c>.</summary>
    public string Path { get; set; } = "";

    /// <summary>The text, as an expression: a secret parameter's value is its placeholder (<c>{pg-password.value}</c>).</summary>
    public string? Content { get; set; }

    /// <summary>The file the text comes from, relative to the manifest. Loading the manifest reads it into <see cref="Content"/>.</summary>
    public string? Source { get; set; }

    /// <summary>The permissions, as octal digits (<c>0644</c>).</summary>
    public string Mode { get; set; } = "0644";

    public int Uid { get; set; }

    public int Gid { get; set; }
}

/// <summary>The files of one resource, and why some are missing.</summary>
public sealed class ContainerFileSet
{
    public List<ContainerFileEntry> Files { get; set; } = [];

    /// <summary>What was left out, and why, one sentence each.</summary>
    public List<string> Problems { get; set; } = [];
}

/// <summary>
/// Files the AppHost puts in containers (<c>WithContainerFiles</c>). Aspire's manifest leaves them out;
/// <c>AddDeployify()</c> writes them into its manifest entry (see <see cref="TargetSettings"/>).
/// </summary>
public static class ContainerFiles
{
    /// <summary>The name of the files in the manifest entry's <c>settings</c>.</summary>
    public const string ManifestKey = "containerFiles";

    /// <summary>A file larger than this is left out: its text goes into the manifest, which is also kept in state.</summary>
    public const int MaxBytes = 1024 * 1024;

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The files of <paramref name="resource"/>, or null when the AppHost gives it none.</summary>
    public static ContainerFileSet? Read(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<ContainerFileSet>(json, JsonOptions)
            : null;

    /// <summary>
    /// Reads the files that come from disk into the manifest. Done on every load, so an edited file is deployed without
    /// generating the manifest again, and a manifest kept in state has the text it was deployed with.
    /// </summary>
    public static AspireManifest WithContainerFilesRelativeTo(this AspireManifest manifest, string manifestDirectory)
    {
        foreach (var entry in manifest.Resources.Values.Where(r => r.Type == JobAnnotations.WaitsResourceType))
        {
            if (entry.ExtensionData is not { } ext || !ext.TryGetValue("settings", out var json) ||
                json.ValueKind != JsonValueKind.Object || JsonNode.Parse(json.GetRawText()) is not JsonObject settings ||
                settings[ManifestKey] is not JsonObject resources)
            {
                continue;
            }

            foreach (var (name, node) in resources.ToList())
            {
                var set = node.Deserialize<ContainerFileSet>(JsonOptions)!;
                foreach (var file in set.Files.Where(f => f.Source is not null).ToList())
                {
                    Load(file, set, manifestDirectory);
                }

                resources[name] = JsonSerializer.SerializeToNode(set, JsonOptions);
            }

            ext["settings"] = JsonSerializer.SerializeToElement(settings);
        }

        return manifest;
    }

    private static void Load(ContainerFileEntry file, ContainerFileSet set, string manifestDirectory)
    {
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(manifestDirectory,
            file.Source!.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar)));
        string? problem;
        try
        {
            if (new FileInfo(path).Length > MaxBytes)
            {
                problem = $"{path} is larger than 1 MB. Mount it with WithBindMount instead";
            }
            else if (Text(File.ReadAllBytes(path)) is { } text)
            {
                file.Content = ExpressionTemplate.Escape(text);
                file.Source = null;
                return;
            }
            else
            {
                problem = $"{path} isn't a text file. Mount it with WithBindMount instead";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = ex.Message.TrimEnd('.');
        }

        set.Files.Remove(file);
        set.Problems.Add($"{file.Path} is left out: {problem}.");
    }

    private static string? Text(byte[] bytes)
    {
        try
        {
            var text = s_strictUtf8.GetString(bytes);
            return text.Contains('\0') ? null : text;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Warns about files that don't reach their container: every one on a target that can't put files in a container, and
    /// those that couldn't be read on a target that can.
    /// </summary>
    public static void Report(AspireManifest manifest, bool supported, string targetName, IDeploymentReporter reporter)
    {
        foreach (var (name, resource) in manifest.Resources.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            if (Read(resource) is not { } set)
            {
                continue;
            }

            if (!supported)
            {
                reporter.Warn($"The files '{name}' gets with WithContainerFiles are left out: Deployify can't put files in a container on " +
                              $"{targetName}. Add them to the image instead.");
                continue;
            }

            foreach (var problem in set.Problems)
            {
                reporter.Warn($"WithContainerFiles of '{name}': {problem}");
            }
        }
    }
}
