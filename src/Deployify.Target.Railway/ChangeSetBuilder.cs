using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Deployify.Core.Models;

namespace Deployify.Target.Railway;

/// <summary>
/// The services, volumes and buckets of a Railway environment, read from its config and the
/// project's lists of services, volumes and buckets (the config keys them by ID).
/// </summary>
public sealed class LiveEnvironment
{
    private readonly Dictionary<string, RailwayService> _byName;
    private readonly Dictionary<string, string> _volumes;
    private readonly Dictionary<string, string> _volumeNames;
    private readonly Dictionary<string, string> _buckets;

    public LiveEnvironment(
        RailwayEnvironmentSnapshot snapshot,
        IReadOnlyList<RailwayService> services,
        IReadOnlyList<RailwayNamed>? volumes = null,
        IReadOnlyList<RailwayNamed>? buckets = null)
    {
        Snapshot = snapshot;
        var configured = Snapshot.Config["services"] as JsonObject ?? [];
        // A service of the project only exists in this environment when the environment's config has it.
        _byName = services
            .Where(s => Present(configured[s.Id]))
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        _volumes = InEnvironment(volumes, Snapshot.Config["volumes"] as JsonObject);
        _volumeNames = (volumes ?? []).GroupBy(v => v.Id).ToDictionary(g => g.Key, g => g.First().Name, StringComparer.Ordinal);
        _buckets = InEnvironment(buckets, Snapshot.Config["buckets"] as JsonObject);
    }

    public RailwayEnvironmentSnapshot Snapshot { get; }

    public RailwayService? Service(string name) => _byName.GetValueOrDefault(name);

    public IEnumerable<RailwayService> Services => _byName.Values;

    /// <summary>The ID of the named volume when it exists in this environment.</summary>
    public string? VolumeId(string name) => _volumes.GetValueOrDefault(name);

    /// <summary>The ID of the named bucket when it is deployed in this environment.</summary>
    public string? BucketId(string name) => _buckets.GetValueOrDefault(name);

    /// <summary>The ID of a resource of any type, by its address' type and name.</summary>
    public string? Id(string type, string name) => type switch
    {
        "volume" => VolumeId(name),
        "bucket" => BucketId(name),
        _ => Service(name)?.Id
    };

    /// <summary>The service's config in this environment: <c>source</c>, <c>deploy</c>, <c>variables</c>, <c>networking</c>, <c>volumeMounts</c>.</summary>
    public JsonObject Config(RailwayService service)
        => (Snapshot.Config["services"] as JsonObject)?[service.Id] as JsonObject ?? [];

    /// <summary>The partial that owns the resource; null when none does. Services and databases share their names.</summary>
    public string? Owner(string type, string name)
        => Snapshot.Partials is not { } partials ? null
            : type is "service" or "database"
                ? partials.GetValueOrDefault($"service.{name}") ?? partials.GetValueOrDefault($"database.{name}")
                : partials.GetValueOrDefault($"{type}.{name}");

    /// <summary>
    /// What <paramref name="partial"/> deployed under this name, <c>service</c> or <c>database</c>, or null when that isn't
    /// clear: it owns neither, or both, when one was deleted and its entry stayed. On Railway both are services; the
    /// address it is owned by tells them apart.
    /// </summary>
    public string? DeployedAs(string name, string partial)
        => (Snapshot.Partials?.GetValueOrDefault($"database.{name}") == partial, Snapshot.Partials?.GetValueOrDefault($"service.{name}") == partial) switch
        {
            (true, false) => "database",
            (false, true) => "service",
            _ => null
        };

    /// <summary>True when the service has a generated or custom domain in this environment.</summary>
    public bool HasDomain(RailwayService service)
        => Config(service)["networking"] is JsonObject networking &&
           ((networking["serviceDomains"] as JsonObject)?.Count > 0 || (networking["customDomains"] as JsonObject)?.Count > 0);

    /// <summary>The service's volume mounts in the shape change sets use: <c>{ name: { volume: "volume.name", mountPath } }</c>.</summary>
    public JsonObject VolumeAttachments(RailwayService service)
    {
        var result = new JsonObject();
        foreach (var (id, mount) in Config(service)["volumeMounts"] as JsonObject ?? [])
        {
            if (mount?["mountPath"]?.GetValue<string>() is { } path)
            {
                var name = _volumeNames.GetValueOrDefault(id, id);
                result[name] = new JsonObject { ["volume"] = $"volume.{name}", ["mountPath"] = path };
            }
        }

        return result;
    }

    /// <summary>The IDs of the volumes mounted into the service.</summary>
    public IReadOnlyList<string> MountedVolumeIds(RailwayService service)
        => [.. (Config(service)["volumeMounts"] as JsonObject ?? []).Select(kv => kv.Key)];

    private static bool Present(JsonNode? node)
        => node is JsonObject obj && obj["isDeleted"]?.GetValueKind() != JsonValueKind.True;

    private static Dictionary<string, string> InEnvironment(IReadOnlyList<RailwayNamed>? named, JsonObject? configured)
        => (named ?? [])
            .Where(n => Present(configured?[n.Id]))
            .GroupBy(n => n.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
}

/// <summary>
/// The change set that brings a Railway environment to the generated resources, before Railway
/// previews it, with what the change set can't express.
/// </summary>
public sealed class LocalChangeSet
{
    /// <summary><c>{ version, changes, partial, declared }</c>, ready for <c>environmentPreviewChangeSet</c>.</summary>
    public required JsonObject ChangeSet { get; init; }

    /// <summary>Resources Deployify mustn't touch, by name, with the reason. Plan shows them as unknown; apply refuses.</summary>
    public required IReadOnlyDictionary<string, string> Blocked { get; init; }

    /// <summary>Services that should have a public domain and don't (all new public services are in here too).</summary>
    public required IReadOnlyList<string> MissingDomains { get; init; }

    /// <summary>Resources whose ownership the apply records, though nothing else about them changes.</summary>
    public required bool NeedsClaim { get; init; }

    /// <summary>Notes for the log, such as a database image Deployify leaves alone.</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    /// <summary>Services and databases Deployify owns that the manifest no longer has; <c>apply --prune</c> removes them.</summary>
    public required IReadOnlyList<string> Orphans { get; init; }

    public JsonArray Changes => (JsonArray)ChangeSet["changes"]!;
}

/// <summary>
/// Diffs the generated resources against the live environment into a Railway change set
/// (version 1): <c>resource.create</c>, <c>resource.update</c> (one field), <c>variable.set</c>
/// and <c>variable.delete</c>. Only the fields Deployify sets are compared, so settings changed in
/// the dashboard that Deployify doesn't manage are left alone. Nothing is deleted here: removing
/// what left the manifest is <c>apply --prune</c>'s job, with its safety checks.
/// </summary>
public static class ChangeSetBuilder
{
    public const int Version = 1;

    public static LocalChangeSet Build(GeneratedRailwayApp app, LiveEnvironment live, RailwayTargetConfig cfg)
    {
        var creates = new JsonArray();
        var changes = new JsonArray();
        var blocked = new Dictionary<string, string>(StringComparer.Ordinal);
        var missingDomains = new List<string>();
        var notes = new List<string>();
        var needsClaim = false;

        foreach (var resource in app.Resources)
        {
            var id = live.Id(resource.Type, resource.Name);
            if (id is null)
            {
                // Volumes and buckets first: the services that use them are created in the same change set.
                Create(resource, resource.Type is "volume" or "bucket" ? creates : changes);
                needsClaim = true;
                if (resource.PublicPort is not null)
                {
                    missingDomains.Add(resource.Name);
                }

                continue;
            }

            var owner = live.Owner(resource.Type, resource.Name);
            if (owner != cfg.Partial)
            {
                if (owner is not null)
                {
                    blocked[resource.Name] = owner == "*"
                        ? "it is managed by a Railway IaC file (railway.ts) for the whole project"
                        : $"it is managed by Railway IaC partial '{owner}'";
                    continue;
                }

                if (!Adopted(resource, app, cfg))
                {
                    blocked[resource.Name] =
                        $"a {Kind(resource.Type)} named {resource.Name} already exists in Railway and Deployify didn't create it. " +
                        $"Add \"{AdoptName(resource, app)}\" to TargetConfig.railway.Adopt to let Deployify take it over";
                    continue;
                }

                needsClaim = true;
            }

            if (resource.Type is "service" or "database" && live.DeployedAs(resource.Name, cfg.Partial) is { } deployedAs &&
                deployedAs != resource.Type)
            {
                blocked[resource.Name] = deployedAs == "database"
                    ? "it is deployed as a Railway database, and this would turn it into a container that can't use the database's data and " +
                      $"credentials. Set Databases.{resource.Name}.Mode back to \"Railway\", or move its data away, delete {resource.Name} in Railway and " +
                      "deploy again"
                    : "it is deployed as a container, and a Railway database in its place wouldn't have its data. " +
                      $"Set Databases.{resource.Name}.Mode to \"Container\", or move its data away, delete {resource.Name} in Railway and deploy again";
                continue;
            }

            switch (resource.Type)
            {
                case "database":
                    var service = live.Service(resource.Name)!;
                    var image = live.Config(service)["source"]?["image"]?.GetValue<string>();
                    if (image is not null && image != resource.Image)
                    {
                        notes.Add($"{resource.Name} runs {image} on Railway; Deployify doesn't change a database's image " +
                                  $"(the manifest asks for {resource.Image}). Upgrade it in Railway.");
                    }

                    break;

                case "bucket":
                    var region = resource.Node["config"]?["region"]?.GetValue<string>();
                    var liveRegion = (live.Snapshot.Config["buckets"] as JsonObject)?[id]?["region"]?.GetValue<string>();
                    if (liveRegion is not null && region is not null && liveRegion != region)
                    {
                        notes.Add($"bucket {resource.Name} is in {liveRegion}; a bucket's region can't change, so it stays there " +
                                  $"(the config asks for {region}).");
                    }

                    break;

                case "service":
                    var current = live.Config(live.Service(resource.Name)!);
                    DiffSource(resource, current, changes);
                    DiffDeploy(resource, current, changes);
                    DiffVariables(resource, current, changes);
                    DiffNetworking(resource, current, changes);
                    DiffVolume(resource, live.VolumeAttachments(live.Service(resource.Name)!), changes);
                    if (resource.PublicPort is not null && !live.HasDomain(live.Service(resource.Name)!))
                    {
                        missingDomains.Add(resource.Name);
                    }

                    break;
            }
        }

        // What Deployify owns that the manifest no longer has: apply --prune removes it.
        var declaredNames = app.Resources.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var orphans = new List<string>();
        foreach (var (address, owner) in live.Snapshot.Partials ?? new Dictionary<string, string>())
        {
            var dot = address.IndexOf('.');
            var (type, name) = dot > 0 ? (address[..dot], address[(dot + 1)..]) : ("", address);
            if (owner == cfg.Partial && type is "service" or "database" or "bucket" && !declaredNames.Contains(name) &&
                live.Id(type, name) is not null)
            {
                orphans.Add(name);
            }
        }

        foreach (var orphan in orphans.Distinct().Order(StringComparer.Ordinal))
        {
            notes.Add($"{orphan} is Deployify's in Railway but no longer in the manifest; `deployify apply --prune` removes it.");
        }

        var all = new JsonArray([.. creates.Select(c => c!.DeepClone()), .. changes.Select(c => c!.DeepClone())]);
        var changeSet = new JsonObject
        {
            ["version"] = Version,
            ["changes"] = all,
            ["partial"] = cfg.Partial,
            ["declared"] = new JsonArray([
                .. app.Resources.Where(r => !blocked.ContainsKey(r.Name)).Select(r => (JsonNode)r.Address),
                // Keep owning what prune hasn't removed yet.
                .. orphans.Distinct().Select(o => (JsonNode)live.Snapshot.Partials!.First(p => p.Value == cfg.Partial && p.Key.EndsWith("." + o, StringComparison.Ordinal)).Key)
            ])
        };

        return new LocalChangeSet
        {
            ChangeSet = changeSet,
            Blocked = blocked,
            MissingDomains = missingDomains,
            NeedsClaim = needsClaim,
            Notes = notes,
            Orphans = [.. orphans.Distinct().Order(StringComparer.Ordinal)]
        };
    }

    /// <summary>A volume is adopted with the service that mounts it.</summary>
    private static bool Adopted(RailwayResource resource, GeneratedRailwayApp app, RailwayTargetConfig cfg)
        => cfg.Adopt.Contains(AdoptName(resource, app), StringComparer.Ordinal);

    private static string AdoptName(RailwayResource resource, GeneratedRailwayApp app)
        => resource.Type == "volume"
            ? app.Resources.FirstOrDefault(r => r.VolumeName == resource.Name)?.Name ?? resource.Name
            : resource.Name;

    private static string Kind(string type) => type == "database" ? "service" : type;

    /// <summary>
    /// Turns the change set Railway previewed (with no-op variable sets dropped) into diff entries,
    /// one or more per service, database or bucket; a volume's changes count as its service's.
    /// Blocked resources and <paramref name="unknown"/> ones come out as unknown, whatever their changes.
    /// </summary>
    public static List<DiffEntry> Entries(
        GeneratedRailwayApp app, JsonArray previewed, LocalChangeSet local, IReadOnlyDictionary<string, string> unknown,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? missingCustomDomains = null)
    {
        var entries = new List<DiffEntry>();
        var owners = app.Resources.Where(r => r.VolumeName is not null).ToDictionary(r => r.VolumeName!, r => r.Name, StringComparer.Ordinal);
        string Owner(string address)
        {
            var name = NameOf(address);
            return address.StartsWith("volume.", StringComparison.Ordinal) ? owners.GetValueOrDefault(name, name) : name;
        }

        var byName = previewed.OfType<JsonObject>()
            .GroupBy(c => Owner(c["address"]?.GetValue<string>() ?? ""))
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (var resource in app.Deployables)
        {
            var reason = local.Blocked.GetValueOrDefault(resource.Name) ?? unknown.GetValueOrDefault(resource.Name) ??
                         (resource.VolumeName is { } volume ? local.Blocked.GetValueOrDefault(volume) : null);
            if (reason is not null)
            {
                entries.Add(new DiffEntry { ServiceName = resource.Name, Kind = DiffKind.Unknown, Reason = reason });
                continue;
            }

            var resourceChanges = byName.GetValueOrDefault(resource.Name) ?? [];
            if (resourceChanges.Any(c => Kind(c) == "resource.create" && NameOf(c["address"]!.GetValue<string>()) == resource.Name))
            {
                entries.Add(new DiffEntry { ServiceName = resource.Name, Kind = DiffKind.Added, NewValue = resource.Type });
                continue;
            }

            foreach (var change in resourceChanges)
            {
                entries.Add(Entry(resource, change));
            }

            if (local.MissingDomains.Contains(resource.Name))
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = resource.Name, Kind = DiffKind.Changed, Field = "publicDomain",
                    NewValue = $"generated domain to port {resource.PublicPort}"
                });
            }

            if (missingCustomDomains?.GetValueOrDefault(resource.Name) is { Count: > 0 } custom)
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = resource.Name, Kind = DiffKind.Changed, Field = "customDomains", NewValue = string.Join(", ", custom)
                });
            }

            if (!entries.Any(e => e.ServiceName == resource.Name))
            {
                entries.Add(new DiffEntry { ServiceName = resource.Name, Kind = DiffKind.Unchanged });
            }
        }

        return entries;
    }

    // ── Creates ───────────────────────────────────────────────────────────────

    private static void Create(RailwayResource resource, JsonArray changes)
    {
        changes.Add(new JsonObject
        {
            ["kind"] = "resource.create",
            ["address"] = resource.Address,
            ["resource"] = resource.Node.DeepClone(),
            ["path"] = $"resources.{resource.Address}",
            ["summary"] = $"Create {resource.Type} {resource.Name}",
            ["severity"] = "safe",
            ["deployEffect"] = "deploy"
        });

        // Railway creates a database from its template's default image first; reassert the
        // image in the same change set, as Railway's CLI does, so the first deploy runs it.
        if (resource.Type == "database")
        {
            changes.Add(Update(resource, "source", null, resource.Node["source"]!.DeepClone(), $"Set {resource.Name} source"));
        }
    }

    // ── Updates ───────────────────────────────────────────────────────────────

    private static void DiffSource(RailwayResource resource, JsonObject current, JsonArray changes)
    {
        var desired = resource.Node["source"]!["image"]!.GetValue<string>();
        var live = current["source"]?["image"]?.GetValue<string>();
        if (live == desired)
        {
            return;
        }

        var before = current["source"]?.DeepClone() as JsonObject ?? [];
        if (live is not null)
        {
            before["type"] = "image";
        }

        changes.Add(Update(resource, "source", before.Count == 0 ? null : before, resource.Node["source"]!.DeepClone(),
            $"Update {resource.Name} image"));
    }

    /// <summary>
    /// Compares the deploy settings Deployify manages (health check path and replicas per region)
    /// and keeps every other deploy setting as Railway has it.
    /// </summary>
    private static void DiffDeploy(RailwayResource resource, JsonObject current, JsonArray changes)
    {
        var desired = (JsonObject)resource.Node["deploy"]!;
        var before = current["deploy"]?.DeepClone() as JsonObject ?? [];
        before.Remove("registryCredentials");
        var after = (JsonObject)before.DeepClone();

        if (desired["healthcheckPath"] is { } path)
        {
            after["healthcheckPath"] = path.DeepClone();
        }

        var replicas = desired["numReplicas"]?.GetValue<int>()
                       ?? (desired["multiRegionConfig"] as JsonObject)?.First().Value?["numReplicas"]?.GetValue<int>()
                       ?? 1;
        var liveRegions = (before["multiRegionConfig"] as JsonObject)?
            .Where(kv => kv.Value is not null).Select(kv => kv.Key).ToList() ?? [];
        if (desired["multiRegionConfig"] is JsonObject wanted)
        {
            var regions = new JsonObject();
            foreach (var region in liveRegions.Where(r => !wanted.ContainsKey(r)))
            {
                regions[region] = null; // a region the service leaves
            }

            foreach (var (region, config) in wanted)
            {
                regions[region] = config?.DeepClone();
            }

            after["multiRegionConfig"] = regions;
            after.Remove("numReplicas");
        }
        else if (liveRegions.Count == 1)
        {
            after["multiRegionConfig"] = new JsonObject { [liveRegions[0]] = new JsonObject { ["numReplicas"] = replicas } };
            after.Remove("numReplicas");
        }
        else
        {
            after["numReplicas"] = replicas;
        }

        if (Same(Normalize(before), Normalize(after)))
        {
            return;
        }

        changes.Add(Update(resource, "deploy", before, after, $"Update {resource.Name} deploy settings"));
    }

    /// <summary>
    /// Adds the TCP proxies the service should have. Railway reads <c>networking</c> as a sparse
    /// patch, so ports that aren't named keep their proxy: Deployify never removes one.
    /// </summary>
    private static void DiffNetworking(RailwayResource resource, JsonObject current, JsonArray changes)
    {
        if (resource.Node["networking"]?["tcpProxies"] is not JsonObject wanted || wanted.Count == 0)
        {
            return;
        }

        var live = current["networking"]?["tcpProxies"] as JsonObject ?? [];
        var missing = wanted.Where(kv => live[kv.Key] is null).Select(kv => kv.Key).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var after = new JsonObject
        {
            ["tcpProxies"] = new JsonObject([.. missing.Select(port => KeyValuePair.Create(port, (JsonNode?)new JsonObject()))])
        };
        changes.Add(Update(resource, "networking", current["networking"]?.DeepClone(), after,
            $"Add public TCP proxy for {resource.Name} port(s) {string.Join(", ", missing)}"));
    }

    /// <summary>Mounts the service's volume where the AppHost says. A volume the AppHost dropped stays mounted, with its data.</summary>
    private static void DiffVolume(RailwayResource resource, JsonObject live, JsonArray changes)
    {
        if (resource.Node["volumeAttachments"] is not JsonObject wanted)
        {
            return;
        }

        if (Same(Normalize(live), Normalize(wanted)))
        {
            return;
        }

        changes.Add(Update(resource, "volumeAttachments", live.Count == 0 ? null : live, wanted.DeepClone(),
            $"Mount {resource.VolumeName} into {resource.Name}"));
    }

    /// <summary>
    /// Plans a set for every variable whose live value differs or can't be read (Railway masks
    /// secrets and sealed values; its preview compares those against the real value and drops the
    /// ones that match), and a delete for every live variable the service no longer declares.
    /// </summary>
    private static void DiffVariables(RailwayResource resource, JsonObject current, JsonArray changes)
    {
        var live = current["variables"] as JsonObject ?? [];
        foreach (var (key, value) in resource.Variables)
        {
            var desired = value!["value"]!.GetValue<string>();
            var known = live[key] is JsonObject entry ? LiteralOf(entry) : null;
            if (known is not null && known == desired)
            {
                continue;
            }

            changes.Add(new JsonObject
            {
                ["kind"] = "variable.set",
                ["address"] = resource.Address,
                ["variable"] = key,
                ["after"] = value.DeepClone(),
                ["path"] = $"resources.{resource.Address}.variables.{key}",
                ["summary"] = $"{(live.ContainsKey(key) ? "Update" : "Set")} variable {resource.Name}.{key}",
                ["severity"] = "safe",
                ["deployEffect"] = "deploy"
            });
        }

        foreach (var (key, entry) in live)
        {
            if (entry is null || resource.Variables.ContainsKey(key))
            {
                continue;
            }

            changes.Add(new JsonObject
            {
                ["kind"] = "variable.delete",
                ["address"] = resource.Address,
                ["variable"] = key,
                ["previous"] = entry.DeepClone(),
                ["path"] = $"resources.{resource.Address}.variables.{key}",
                ["summary"] = $"Delete variable {resource.Name}.{key}",
                ["severity"] = "destructive",
                ["deployEffect"] = "deploy"
            });
        }
    }

    /// <summary>The value Railway shows for a variable, or null when it is masked or sealed.</summary>
    private static string? LiteralOf(JsonObject entry)
    {
        if (entry["isSealed"]?.GetValueKind() == JsonValueKind.True)
        {
            return null;
        }

        var value = entry["value"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        return value is null or "" or "*****" ? null : value;
    }

    private static JsonObject Update(RailwayResource resource, string field, JsonNode? before, JsonNode? after, string summary) => new()
    {
        ["kind"] = "resource.update",
        ["address"] = resource.Address,
        ["field"] = field,
        ["before"] = before,
        ["after"] = after,
        ["path"] = $"resources.{resource.Address}.{field}",
        ["summary"] = summary,
        ["severity"] = "safe",
        ["deployEffect"] = "deploy"
    };

    // ── Entries ───────────────────────────────────────────────────────────────

    private static DiffEntry Entry(RailwayResource resource, JsonObject change)
    {
        var kind = Kind(change);
        if (kind is "variable.set" or "variable.delete")
        {
            var key = change["variable"]?.GetValue<string>() ?? "";
            var secret = resource.SecretVariables.Contains(key);
            return new DiffEntry
            {
                ServiceName = resource.Name,
                Kind = DiffKind.Changed,
                Field = $"variables.{key}",
                OldValue = kind == "variable.delete" ? Shown(change["previous"]?["value"], secret) : null,
                NewValue = kind == "variable.set" ? Shown(change["after"]?["value"], secret) : null
            };
        }

        if (kind == "resource.create")
        {
            // A volume created for a service that already exists.
            return new DiffEntry
            {
                ServiceName = resource.Name, Kind = DiffKind.Changed, Field = "volume",
                NewValue = NameOf(change["address"]?.GetValue<string>() ?? "")
            };
        }

        return new DiffEntry
        {
            ServiceName = resource.Name,
            Kind = DiffKind.Changed,
            Field = change["field"]?.GetValue<string>() ?? kind,
            OldValue = Compact(change["before"]),
            NewValue = Compact(change["after"])
        };
    }

    private static string? Shown(JsonNode? value, bool secret)
        => value is null ? null : secret ? "(secret)" : value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();

    private static string? Compact(JsonNode? node)
        => node switch
        {
            null => null,
            JsonObject o when o["registryCredentials"] is not null => WithoutCredentials(o).ToJsonString(),
            _ => node.ToJsonString()
        };

    private static JsonObject WithoutCredentials(JsonObject o)
    {
        var copy = o.DeepClone().AsObject();
        copy.Remove("registryCredentials");
        return copy;
    }

    private static string Kind(JsonObject change) => change["kind"]?.GetValue<string>() ?? "";

    private static string NameOf(string address) => address.IndexOf('.') is var dot and > 0 ? address[(dot + 1)..] : address;

    private static string TypeOf(string address) => address.IndexOf('.') is var dot and > 0 ? address[..dot] : "service";

    /// <summary>Drops nulls and empty objects, so a cleared setting and a missing one compare equal.</summary>
    private static JsonNode? Normalize(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return node?.DeepClone();
        }

        var result = new JsonObject();
        foreach (var (key, value) in obj.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var normalized = Normalize(value);
            if (normalized is null || normalized is JsonObject { Count: 0 })
            {
                continue;
            }

            result[key] = normalized;
        }

        return result;
    }

    private static bool Same(JsonNode? a, JsonNode? b) => (a?.ToJsonString() ?? "null") == (b?.ToJsonString() ?? "null");
}
