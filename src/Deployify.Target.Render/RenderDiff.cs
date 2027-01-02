using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Deployify.Core.Models;

namespace Deployify.Target.Render;

/// <summary>What exists on Render for one environment, as far as Deployify cares.</summary>
public sealed class RenderLive
{
    public required string OwnerId { get; init; }

    /// <summary>The project environment, or null when it doesn't exist yet.</summary>
    public RenderEnvironment? Environment { get; init; }

    /// <summary>The services in the environment, by name.</summary>
    public Dictionary<string, RenderService> Services { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Each service's environment variables, by service ID, for the services the plan compares.</summary>
    public Dictionary<string, IReadOnlyDictionary<string, string>> EnvVars { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Each web service's custom domain names, by service ID.</summary>
    public Dictionary<string, IReadOnlyList<string>> CustomDomains { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Each service's latest deploys, newest first, by service ID, for the services the plan compares.</summary>
    public Dictionary<string, IReadOnlyList<RenderDeploy>> Deploys { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Postgres databases and Key Value instances, by name.</summary>
    public Dictionary<string, RenderDatastore> Datastores { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Compares what Deployify wants with what runs, service by service. Only the settings Deployify
/// manages are compared, and whether the live deploy has them. Secret values are compared too
/// (Render returns them), but shown masked.
/// </summary>
public static class RenderDiff
{
    public static List<DiffEntry> Compare(GeneratedRender desired, RenderLive live)
    {
        var entries = new List<DiffEntry>();
        foreach (var service in desired.Services)
        {
            if (!live.Services.TryGetValue(service.Name, out var current))
            {
                entries.Add(new DiffEntry { ServiceName = service.Resource, Kind = DiffKind.Added, NewValue = service.ApiType });
                continue;
            }

            var changes = new List<(string Field, string? Old, string? New)>();
            void Check(string field, string? have, string? want)
            {
                if (!string.Equals(have ?? "", want ?? "", StringComparison.Ordinal))
                {
                    changes.Add((field, have, want));
                }
            }

            Check("type", current.Type, service.ApiType);
            Check("region", current.Region, desired.Region);
            var deploys = live.Deploys.GetValueOrDefault(current.Id);
            Check("image", deploys is null ? current.ImagePath : RenderServing.Image(deploys, current.ImagePath), service.ImagePath);
            if (deploys is not null && RenderServing.Outdated(deploys) is { } outdated)
            {
                changes.Add(("deploy", outdated, "a new deploy"));
            }

            Check("plan", current.Plan, service.Plan);
            Check("numInstances", Num(current.NumInstances), Num(service.Instances));
            if (service.Type == RenderServiceType.Web)
            {
                Check("healthCheckPath", current.HealthCheckPath, service.HealthCheckPath);
            }

            Check("disk", Disk(current.Disk), service.Disk is { } d ? $"{d.MountPath} ({d.SizeGB} GB)" : null);

            if (live.EnvVars.TryGetValue(current.Id, out var env))
            {
                foreach (var (key, value) in service.Env)
                {
                    var secret = service.SecretKeys.Contains(key);
                    if (!env.TryGetValue(key, out var have))
                    {
                        changes.Add(($"env.{key}", null, secret ? "(secret)" : value));
                    }
                    else if (have != value)
                    {
                        changes.Add(($"env.{key}", secret ? "(secret)" : have, secret ? "(secret, changed)" : value));
                    }
                }

                foreach (var key in env.Keys.Where(k => !service.Env.ContainsKey(k)).Order(StringComparer.Ordinal))
                {
                    changes.Add(($"env.{key}", "(set)", null));
                }
            }

            if (live.CustomDomains.TryGetValue(current.Id, out var domains))
            {
                foreach (var domain in service.CustomDomains.Where(d => !domains.Contains(d, StringComparer.OrdinalIgnoreCase)))
                {
                    changes.Add(("customDomain", null, domain));
                }
            }

            entries.AddRange(changes.Count == 0
                ? [new DiffEntry { ServiceName = service.Resource, Kind = DiffKind.Unchanged }]
                : changes.Select(c => new DiffEntry
                {
                    ServiceName = service.Resource, Kind = DiffKind.Changed, Field = c.Field, OldValue = c.Old, NewValue = c.New
                }));
        }

        foreach (var db in desired.Databases)
        {
            entries.Add(live.Datastores.ContainsKey(db.Name)
                ? new DiffEntry { ServiceName = db.Resource, Kind = DiffKind.Unchanged }
                : new DiffEntry { ServiceName = db.Resource, Kind = DiffKind.Added, NewValue = db.IsPostgres ? "postgres" : "keyValue" });
        }

        // A service in the environment that the AppHost no longer has. Its name is shown as the
        // resource it was made from, when the prefix says so.
        var wanted = desired.Services.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, service) in live.Services.Where(s => !wanted.Contains(s.Key)).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            entries.Add(new DiffEntry
            {
                ServiceName = ResourceOf(name, desired.Prefix), Kind = DiffKind.Removed, OldValue = service.Type
            });
        }

        return entries;
    }

    /// <summary>The resource a Render name was made from: the name without the prefix.</summary>
    public static string ResourceOf(string name, string prefix)
        => name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length ? name[prefix.Length..] : name;

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string? Disk(RenderDisk? disk) => disk is null ? null : $"{disk.MountPath} ({disk.SizeGB} GB)";
}
