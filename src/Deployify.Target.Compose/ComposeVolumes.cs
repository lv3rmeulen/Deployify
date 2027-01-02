using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Target.Compose;

/// <summary>
/// A mount from the AppHost: a named volume (<c>WithVolume</c>, <c>WithDataVolume</c>) or a bind mount
/// (<c>WithBindMount</c>), written in Compose's long syntax.
/// </summary>
/// <param name="Type"><c>volume</c> or <c>bind</c>.</param>
/// <param name="Source">For a volume, its key in the compose file's <c>volumes</c>; for a bind mount, the path on the Docker host.</param>
/// <param name="Target">Where the container sees it.</param>
/// <param name="ReadOnly">Mounted read-only.</param>
public sealed record ComposeMount(string Type, string Source, string Target, bool ReadOnly)
{
    public const string VolumeType = "volume";
    public const string BindType = "bind";

    public bool IsVolume => Type == VolumeType;
}

/// <summary>
/// Volumes and bind mounts on Compose, from the manifest's <c>volumes</c> and <c>bindMounts</c>. A
/// volume becomes a named volume of the Compose project, so Compose creates it as
/// <c>{project}_{name}</c> and <c>destroy --volumes</c> removes it with the project's other volumes.
/// An unnamed volume gets a stable name too (<c>{service}-volume-{n}</c>), so its data survives a
/// redeploy, as on Nomad. A bind mount's source is the path the manifest gives, which Deployify
/// resolves next to the manifest (see <see cref="AspireManifestExtensions.WithBindMountsRelativeTo"/>).
/// </summary>
public static class ComposeVolumes
{
    /// <summary>The mounts of <paramref name="resource"/>: its volumes, then its bind mounts.</summary>
    public static IReadOnlyList<ComposeMount> Read(string service, AspireResource resource)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return [];
        }

        var mounts = new List<ComposeMount>();
        if (ext.TryGetValue("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var v in volumes.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object))
            {
                index++;
                if (Str(v, "target") is not { Length: > 0 } target)
                {
                    continue;
                }

                var name = Str(v, "name") is { Length: > 0 } n ? n : $"{service}-volume-{index}";
                mounts.Add(new ComposeMount(ComposeMount.VolumeType, Key(name), target, ReadOnly(v)));
            }
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in binds.EnumerateArray().Where(b => b.ValueKind == JsonValueKind.Object))
            {
                if (Str(b, "source") is { Length: > 0 } source && Str(b, "target") is { Length: > 0 } target)
                {
                    mounts.Add(new ComposeMount(ComposeMount.BindType, source, target, ReadOnly(b)));
                }
            }
        }

        return mounts;
    }

    /// <summary>
    /// A volume name Compose accepts as a key: letters, digits, <c>_</c>, <c>.</c> and <c>-</c>,
    /// starting with a letter or digit. Other characters become <c>-</c>.
    /// </summary>
    public static string Key(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '-');
        }

        var key = sb.ToString().TrimStart('_', '.', '-');
        return key.Length > 0 ? key : "volume";
    }

    /// <summary>
    /// The named volumes a <c>bindMounts</c> entry from the target config refers to: its source,
    /// when that is a volume declared in <see cref="ComposeTargetConfig.Volumes"/>.
    /// </summary>
    public static string? ConfiguredVolume(string entry, ComposeTargetConfig cfg)
        => entry.Split(':')[0] is { Length: > 0 } source && cfg.Volumes.ContainsKey(source) ? source : null;

    /// <summary>The volumes to declare for <paramref name="services"/>, each with its driver from the target config.</summary>
    public static Dictionary<string, string?> Declared(IEnumerable<ComposeService> services, ComposeTargetConfig cfg)
    {
        var declared = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var svc in services)
        {
            foreach (var name in svc.Mounts.Where(m => m.IsVolume).Select(m => m.Source)
                         .Concat(svc.BindMounts.Select(e => ConfiguredVolume(e, cfg)).OfType<string>()))
            {
                declared[name] = cfg.Volumes.TryGetValue(name, out var driver) ? driver : null;
            }
        }

        return new Dictionary<string, string?>(declared, StringComparer.Ordinal);
    }

    private static bool ReadOnly(JsonElement e) => e.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True;

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
