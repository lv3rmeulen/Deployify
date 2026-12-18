using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>A volume of a service: a Nomad host volume, mounted into the service's task.</summary>
/// <param name="Label">The name of the group's <c>volume</c> block, which the task's <c>volume_mount</c> refers to.</param>
/// <param name="Source">The host volume: the Aspire volume's name.</param>
/// <param name="Target">Where the task sees it.</param>
/// <param name="ReadOnly">Mounted read-only.</param>
public sealed record NomadVolume(string Label, string Source, string Target, bool ReadOnly);

/// <summary>
/// Volumes on Nomad, for the Nomad and Nomad + Consul targets. Each volume an Aspire resource has
/// (<c>WithVolume</c>, <c>WithDataVolume</c>) becomes a Nomad host volume of the same name, which
/// the job mounts. A host volume lives on one node, so Nomad keeps the service on that node, with
/// its data, instead of starting it with an empty folder somewhere else.
/// </summary>
/// <remarks>
/// <c>apply</c> creates a missing host volume through Nomad's API (dynamic host volumes, Nomad 1.10
/// or later) in the job's namespace, on a node in the environment's datacenters. With
/// <c>createVolumes: false</c>, the host volumes must be in the Nomad clients' configuration instead.
/// Bind mounts name files on the machine that ran the AppHost, which Nomad's nodes don't have, so
/// they are left out with a warning.
/// </remarks>
public static class NomadVolumes
{
    /// <summary>How long <see cref="EnsureAsync"/> waits for a new host volume to be ready.</summary>
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long <see cref="DeleteAsync"/> waits for a stopped job to release its volumes.</summary>
    public static readonly TimeSpan ReleaseTimeout = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>The volumes of <paramref name="resource"/>, from the manifest's <c>volumes</c>; warns about its bind mounts.</summary>
    public static IReadOnlyList<NomadVolume> Read(string job, AspireResource resource, ILogger logger)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return [];
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == JsonValueKind.Array && binds.GetArrayLength() > 0)
        {
            logger.LogWarning(
                "{Service} has bind mounts, which name files on this machine that Nomad's nodes don't have; they are left out. " +
                "Use a volume instead.", job);
        }

        if (!ext.TryGetValue("volumes", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var volumes = new List<NomadVolume>();
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var v in list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object))
        {
            index++;
            var target = Str(v, "target");
            if (string.IsNullOrWhiteSpace(target))
            {
                logger.LogWarning("A volume of {Service} has no target path, so it isn't mounted.", job);
                continue;
            }

            // An unnamed volume still gets a stable name, so its data survives a redeploy.
            var source = Str(v, "name") is { Length: > 0 } name ? name : $"{job}-volume-{index}";
            var label = Label(source);
            for (var n = 2; !labels.Add(label); n++)
            {
                label = $"{Label(source)}_{n}";
            }

            volumes.Add(new NomadVolume(label, source, target,
                v.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True));
        }

        return volumes;
    }

    /// <summary>Warns when more than one allocation would share a service's volumes.</summary>
    public static void WarnIfShared(string job, IReadOnlyList<NomadVolume> volumes, int count, ILogger logger)
    {
        if (volumes.Count > 0 && count > 1)
        {
            logger.LogWarning(
                "{Service} has a volume and a count of {Count}: all its allocations run on the volume's node and share the volume.",
                job, count);
        }
    }

    /// <summary>The group's <c>volume</c> blocks, or null when there are none.</summary>
    public static Dictionary<string, NomadVolumeRequest>? Group(IReadOnlyList<NomadVolume> volumes)
        => volumes.Count == 0
            ? null
            : volumes.ToDictionary(v => v.Label, v => new NomadVolumeRequest
            {
                Name = v.Label,
                Type = "host",
                Source = v.Source,
                ReadOnly = v.ReadOnly
            }, StringComparer.Ordinal);

    /// <summary>The task's <c>volume_mount</c> blocks, or null when there are none.</summary>
    public static List<NomadVolumeMount>? Mounts(IReadOnlyList<NomadVolume> volumes)
        => volumes.Count == 0
            ? null
            : [.. volumes.Select(v => new NomadVolumeMount { Volume = v.Label, Destination = v.Target, ReadOnly = v.ReadOnly })];

    /// <summary>
    /// Why a canary or blue-green rollout can't run for a service with these volumes, or null when
    /// it can: the new allocations would run next to the old ones and write to the same data.
    /// </summary>
    public static string? StrategyUnsupportedReason(IReadOnlyList<NomadVolume> volumes)
        => volumes.Any(v => !v.ReadOnly)
            ? $"it has a volume ({string.Join(", ", volumes.Where(v => !v.ReadOnly).Select(v => v.Source))}), " +
              "and the new version would run next to the old one on the volume's node, both writing to it"
            : null;

    /// <summary>
    /// Creates each host volume that Nomad doesn't have yet in the client's namespace, on a node in
    /// one of <paramref name="datacenters"/>, and waits until it is ready.
    /// </summary>
    public static async Task EnsureAsync(
        NomadClient client, IReadOnlyList<NomadVolume> volumes, IReadOnlyList<string> datacenters, ILogger logger,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (volumes.Count == 0)
        {
            return;
        }

        delay ??= Task.Delay;
        var existing = await client.ListHostVolumesAsync(ct);
        foreach (var name in volumes.Select(v => v.Source).Distinct(StringComparer.Ordinal))
        {
            if (existing.FirstOrDefault(v => v.Name == name) is { } found)
            {
                if (found.State != "ready")
                {
                    await WaitReadyAsync(client, found.Id, name, delay, ct);
                }

                continue;
            }

            string id;
            try
            {
                id = await client.CreateHostVolumeAsync(name, DatacenterConstraint(datacenters), ct);
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                throw new InvalidOperationException(
                    $"Nomad couldn't create the host volume '{name}' ({ex.Message}). Creating host volumes needs Nomad " +
                    "1.10 or later and permission to write host volumes in the namespace. Otherwise configure a host " +
                    $"volume named '{name}' on a Nomad client and set createVolumes to false.", ex);
            }

            logger.LogInformation("Created Nomad host volume {Volume}.", name);
            await WaitReadyAsync(client, id, name, delay, ct);
        }
    }

    /// <summary>The host volumes a job (GET /v1/job/:id JSON) mounts, by name.</summary>
    public static IReadOnlyList<string> Sources(string jobJson)
    {
        using var doc = JsonDocument.Parse(jobJson);
        if (!doc.RootElement.TryGetProperty("TaskGroups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. groups.EnumerateArray()
                .Where(g => g.TryGetProperty("Volumes", out var vs) && vs.ValueKind == JsonValueKind.Object)
                .SelectMany(g => g.GetProperty("Volumes").EnumerateObject().Select(p => p.Value))
                .Where(v => Str(v, "Type") == "host" && Str(v, "Source") is { Length: > 0 })
                .Select(v => Str(v, "Source")!)
                .Distinct(StringComparer.Ordinal)
        ];
    }

    /// <summary>
    /// Deletes the host volumes named <paramref name="names"/> that Nomad created (host volumes from a
    /// client's configuration can't be deleted through the API, so they stay). Waits while a stopped
    /// job's allocations still hold a volume. Returns the names it deleted.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DeleteAsync(
        NomadClient client, IReadOnlyList<string> names, ILogger logger, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        var deleted = new List<string>();
        if (names.Count == 0)
        {
            return deleted;
        }

        foreach (var volume in (await client.ListHostVolumesAsync(ct)).Where(v => names.Contains(v.Name, StringComparer.Ordinal)))
        {
            var deadline = DateTimeOffset.UtcNow + ReleaseTimeout;
            while (true)
            {
                try
                {
                    await client.DeleteHostVolumeAsync(volume.Id, ct);
                    break;
                }
                catch (System.Net.Http.HttpRequestException ex) when (DateTimeOffset.UtcNow < deadline &&
                                                                    ex.Message.Contains("in use", StringComparison.OrdinalIgnoreCase))
                {
                    await delay(PollInterval, ct); // the job's allocations are still stopping
                }
            }

            logger.LogInformation("Deleted Nomad host volume {Volume} and its data.", volume.Name);
            deleted.Add(volume.Name);
        }

        return deleted;
    }

    private static async Task WaitReadyAsync(
        NomadClient client, string id, string name, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + ReadyTimeout;
        while (true)
        {
            var state = await client.GetHostVolumeStateAsync(id, ct);
            if (state == "ready")
            {
                return;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new InvalidOperationException(
                    $"The Nomad host volume '{name}' is still {state ?? "missing"} after {ReadyTimeout.TotalMinutes:0} minutes.");
            }

            await delay(PollInterval, ct);
        }
    }

    /// <summary>Keeps a new volume in the environment's datacenters; none when one of them is a wildcard.</summary>
    private static List<NomadConstraint>? DatacenterConstraint(IReadOnlyList<string> datacenters)
        => datacenters.Count == 0 || datacenters.Any(d => d.Contains('*'))
            ? null
            : [new NomadConstraint { LTarget = "${node.datacenter}", RTarget = string.Join(",", datacenters), Operand = "set_contains_any" }];

    /// <summary>Group volume names keep letters, digits, '-' and '_'.</summary>
    private static string Label(string source)
        => new(source.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
