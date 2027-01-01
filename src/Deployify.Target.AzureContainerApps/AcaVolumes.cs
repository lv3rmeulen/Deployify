using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>What a Container Apps target does with the volumes of the AppHost's containers.</summary>
public enum AcaVolumeMode
{
    /// <summary>
    /// Stop: a Container App has no disk of its own that outlives a revision or a restart, so the
    /// volume's data would be lost. The default, so that never happens unnoticed.
    /// </summary>
    Refuse,

    /// <summary>An Azure Files share per volume, in <see cref="AcaTargetConfig.StorageAccount"/>.</summary>
    AzureFiles,

    /// <summary>An <c>EmptyDir</c>: kept while a replica runs, lost with it. For caches and scratch data.</summary>
    Ephemeral
}

/// <summary>One volume of a service: its name in the AppHost, and where it's mounted.</summary>
public sealed record AcaVolume(string Source, string Target, bool ReadOnly)
{
    /// <summary>The volume's name in the app's template (lowercase letters, digits and '-').</summary>
    public string Name { get; init; } = "";
}

/// <summary>Reading volumes from the manifest, and the Azure names they get.</summary>
public static class AcaVolumes
{
    /// <summary>
    /// The volumes of <paramref name="resource"/>, from the manifest's <c>volumes</c>. An unnamed volume
    /// gets a stable name, <c>{service}-volume-{n}</c>, so its share is the same on every deploy.
    /// </summary>
    public static IReadOnlyList<AcaVolume> Read(string service, AspireResource resource)
    {
        if (resource.ExtensionData is not { } ext || !ext.TryGetValue("volumes", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var volumes = new List<AcaVolume>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var v in list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object))
        {
            index++;
            if (Str(v, "target") is not { Length: > 0 } target)
            {
                continue;
            }

            var source = Str(v, "name") is { Length: > 0 } name ? name : $"{service}-volume-{index}";
            var volumeName = Sanitize(source, 32);
            for (var n = 2; !names.Add(volumeName); n++)
            {
                volumeName = Sanitize($"{source}-{n}", 32);
            }

            volumes.Add(new AcaVolume(source, target, v.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True)
            {
                Name = volumeName
            });
        }

        return volumes;
    }

    /// <summary>Whether the resource has bind mounts: files on this machine, which a Container App can't reach.</summary>
    public static bool HasBindMounts(AspireResource resource)
        => resource.ExtensionData is { } ext && ext.TryGetValue("bindMounts", out var binds) &&
           binds.ValueKind == JsonValueKind.Array && binds.GetArrayLength() > 0;

    /// <summary>
    /// The storage account of the shares: <see cref="AcaTargetConfig.StorageAccount"/>, or else a name of Deployify's own.
    /// Account names are shared by all of Azure, so that one follows from the subscription and the resource group.
    /// </summary>
    public static string Account(AcaTargetConfig cfg)
        => !string.IsNullOrWhiteSpace(cfg.StorageAccount)
            ? cfg.StorageAccount.Trim()
            : "deployify" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{cfg.SubscriptionId}/{AccountGroup(cfg)}".ToLowerInvariant())))[..13];

    /// <summary>The storage account's resource group.</summary>
    public static string AccountGroup(AcaTargetConfig cfg)
        => string.IsNullOrWhiteSpace(cfg.StorageAccountResourceGroup) ? cfg.ResourceGroup : cfg.StorageAccountResourceGroup;

    /// <summary>
    /// The Azure Files share of a volume: per Deployify environment, so environments sharing a storage
    /// account (a PR environment and its base) never share data. At most 63 characters.
    /// </summary>
    public static string ShareName(AcaTargetConfig cfg, AcaVolume volume)
        => Sanitize($"{cfg.DeployifyEnvironment ?? cfg.EnvironmentName}-{volume.Source}", 63);

    /// <summary>
    /// The name the share is registered under on the Container Apps environment, which all
    /// environments deployed there share; derived from the share's name. At most 32 characters.
    /// </summary>
    public static string StorageName(AcaTargetConfig cfg, AcaVolume volume) => Sanitize(ShareName(cfg, volume), 32);

    /// <summary>
    /// Lowercase letters, digits and single '-', starting with a letter or digit and at most
    /// <paramref name="max"/> characters; longer names are shortened with a hash of the whole.
    /// </summary>
    internal static string Sanitize(string raw, int max)
    {
        var name = new StringBuilder(raw.Length);
        foreach (var c in raw.ToLowerInvariant())
        {
            var next = char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '-';
            if (next == '-' && (name.Length == 0 || name[^1] == '-'))
            {
                continue;
            }

            name.Append(next);
        }

        var result = name.ToString().TrimEnd('-');
        if (result.Length < 3)
        {
            result = (result + "-vol").TrimStart('-');
        }

        if (result.Length <= max)
        {
            return result;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..6].ToLowerInvariant();
        return $"{result[..(max - 7)].TrimEnd('-')}-{hash}";
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
