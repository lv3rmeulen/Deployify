using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Deployify.Core.Models;

namespace Deployify.Target.Fly;

/// <summary>One app as it exists on Fly, with what Deployify compares.</summary>
public sealed class FlyLiveApp
{
    public required FlyApp App { get; init; }

    /// <summary>The app's own Machines: not destroyed, and not a release command's.</summary>
    public IReadOnlyList<FlyMachine> Machines { get; init; } = [];

    public FlySecrets Secrets { get; init; } = FlySecrets.None;

    public IReadOnlyList<FlyVolume> Volumes { get; init; } = [];

    public IReadOnlyList<FlyIp> Ips { get; init; } = [];

    public IReadOnlyList<FlyCertificate> Certificates { get; init; } = [];

    /// <summary>The app's ownership marker (the DEPLOYIFY_OWNER secret), or null when it has none.</summary>
    public string? Owner { get; init; }

    public bool HasMarker { get; init; }
}

/// <summary>What exists on Fly for one environment, as far as Deployify cares.</summary>
public sealed class FlyLive
{
    /// <summary>The apps Deployify deploys that exist, by name.</summary>
    public Dictionary<string, FlyLiveApp> Apps { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Apps Deployify created for this environment that the AppHost no longer has, by name.</summary>
    public Dictionary<string, FlyLiveApp> Orphans { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Managed Postgres clusters, by name.</summary>
    public Dictionary<string, FlyPostgres> Databases { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Compares what Deployify wants with what runs, app by app. Machines carry a hash of the config
/// Deployify gave them, so a Machine that runs an older config shows up even for a setting the
/// field list below doesn't name. Secret values are compared when the token may read them.
/// </summary>
public static class FlyDiff
{
    /// <summary>The app secret that marks an app as Deployify's, holding the name prefix it was made with.</summary>
    public const string OwnerSecret = "DEPLOYIFY_OWNER";

    public static List<DiffEntry> Compare(GeneratedFly desired, FlyLive live)
    {
        var entries = new List<DiffEntry>();
        foreach (var app in desired.Apps)
        {
            if (!live.Apps.TryGetValue(app.Name, out var current))
            {
                entries.Add(new DiffEntry { ServiceName = app.Resource, Kind = DiffKind.Added, NewValue = $"app ({app.Exposure.ToString().ToLowerInvariant()})" });
                continue;
            }

            var changes = Changes(app, current);
            entries.AddRange(changes.Count == 0
                ? [new DiffEntry { ServiceName = app.Resource, Kind = DiffKind.Unchanged }]
                : changes.Select(c => new DiffEntry
                {
                    ServiceName = app.Resource, Kind = DiffKind.Changed, Field = c.Field, OldValue = c.Old, NewValue = c.New
                }));
        }

        foreach (var db in desired.Databases)
        {
            entries.Add(live.Databases.ContainsKey(db.Name)
                ? new DiffEntry { ServiceName = db.Resource, Kind = DiffKind.Unchanged }
                : new DiffEntry { ServiceName = db.Resource, Kind = DiffKind.Added, NewValue = "managedPostgres" });
        }

        foreach (var (name, _) in live.Orphans.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            entries.Add(new DiffEntry { ServiceName = ResourceOf(name, desired.Prefix), Kind = DiffKind.Removed, OldValue = "app" });
        }

        return entries;
    }

    /// <summary>What differs between an app and what Deployify wants of it.</summary>
    public static List<(string Field, string? Old, string? New)> Changes(DesiredApp app, FlyLiveApp current)
    {
        var changes = new List<(string Field, string? Old, string? New)>();
        void Check(string field, string? have, string? want)
        {
            if (!string.Equals(have ?? "", want ?? "", StringComparison.Ordinal))
            {
                changes.Add((field, have, want));
            }
        }

        var machines = current.Machines;
        Check("machines", Num(machines.Count), Num(app.Instances));
        Check("regions", Regions(machines.GroupBy(m => m.Region).ToDictionary(g => g.Key, g => g.Count())), Regions(app.MachinesPerRegion));

        var sample = machines.FirstOrDefault(m => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != app.ConfigHash) ?? machines.FirstOrDefault();
        if (sample?.Config is { } config)
        {
            Check("image", FlyApi.Str(config["image"]), app.Image);
            Check("vm", Guest(config["guest"]), $"{app.CpuKind}-cpu-{app.Cpus}x {app.MemoryMb} MB");

            var env = config["env"] as JsonObject ?? [];
            foreach (var (key, value) in app.Env)
            {
                var have = FlyApi.Str(env[key]);
                if (have != value)
                {
                    changes.Add(($"env.{key}", have, value));
                }
            }

            foreach (var key in env.Select(e => e.Key).Where(k => !app.Env.ContainsKey(k)).Order(StringComparer.Ordinal))
            {
                changes.Add(($"env.{key}", FlyApi.Str(env[key]), null));
            }
        }

        var stale = machines.Count(m => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != app.ConfigHash);
        if (stale > 0 && !changes.Any(c => c.Field is "image" or "vm" || c.Field.StartsWith("env.", StringComparison.Ordinal)))
        {
            changes.Add(("config", $"{stale} Machine(s) on an older config", "updated"));
        }

        foreach (var (key, change) in SecretChanges(app, current.Secrets).OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            changes.Add(($"secret.{key}", change.Old, change.New));
        }

        foreach (var domain in app.CustomDomains.Where(d => !current.Certificates.Any(c => string.Equals(c.Hostname, d, StringComparison.OrdinalIgnoreCase))))
        {
            changes.Add(("customDomain", null, domain));
        }

        foreach (var type in MissingIps(app, current.Ips))
        {
            changes.Add(("ip", null, type));
        }

        if (app.Volume is { } volume)
        {
            foreach (var small in current.Volumes.Where(v => v.Name == volume.Name && v.SizeGB < volume.SizeGB))
            {
                changes.Add(("volume", $"{small.Id} ({small.SizeGB} GB)", $"{volume.SizeGB} GB"));
            }
        }

        return changes;
    }

    /// <summary>
    /// The secrets to set (with their value) and delete (null), against what the app has. When
    /// the token can't read values back, every secret is set.
    /// </summary>
    public static Dictionary<string, string?> SecretUpdates(DesiredApp app, FlySecrets live, string owner)
    {
        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in app.Secrets)
        {
            if (!live.ValuesKnown || !live.Values.TryGetValue(key, out var have) || have != value)
            {
                updates[key] = value;
            }
        }

        if (!live.Values.TryGetValue(OwnerSecret, out var marker) || (live.ValuesKnown && marker != owner))
        {
            updates[OwnerSecret] = owner;
        }

        foreach (var key in live.Values.Keys.Where(k => k != OwnerSecret && !app.Secrets.ContainsKey(k)))
        {
            updates[key] = null;
        }

        return updates;
    }

    private static Dictionary<string, (string? Old, string? New)> SecretChanges(DesiredApp app, FlySecrets live)
    {
        var changes = new Dictionary<string, (string? Old, string? New)>(StringComparer.Ordinal);
        foreach (var key in app.Secrets.Keys)
        {
            if (!live.Values.TryGetValue(key, out var have))
            {
                changes[key] = (null, "(secret)");
            }
            else if (live.ValuesKnown && have != app.Secrets[key])
            {
                changes[key] = ("(secret)", "(secret, changed)");
            }
        }

        foreach (var key in live.Values.Keys.Where(k => k != OwnerSecret && !app.Secrets.ContainsKey(k)))
        {
            changes[key] = ("(set)", null);
        }

        return changes;
    }

    /// <summary>The IP types an app needs and doesn't have: Flycast for any app with services, public ones for a public app.</summary>
    public static IEnumerable<string> MissingIps(DesiredApp app, IReadOnlyList<FlyIp> ips)
    {
        if (app.Exposure == FlyExposure.None)
        {
            yield break;
        }

        if (!ips.Any(i => i.Type == "private_v6"))
        {
            yield return "private_v6";
        }

        if (app.Exposure == FlyExposure.Public)
        {
            if (!ips.Any(i => i.Type is "shared_v4" or "v4"))
            {
                yield return "shared_v4";
            }

            if (!ips.Any(i => i.Type == "v6"))
            {
                yield return "v6";
            }
        }
    }

    /// <summary>The resource a Fly name was made from: the name without the prefix.</summary>
    public static string ResourceOf(string name, string prefix)
        => name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length ? name[prefix.Length..] : name;

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Regions(IReadOnlyDictionary<string, int> perRegion)
        => string.Join(", ", perRegion.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Key}:{Num(r.Value)}"));

    private static string? Guest(JsonNode? guest)
        => guest is null
            ? null
            : $"{FlyApi.Str(guest["cpu_kind"]) ?? "shared"}-cpu-{FlyApi.Str(guest["cpus"]) ?? "1"}x {FlyApi.Str(guest["memory_mb"]) ?? "256"} MB";
}
