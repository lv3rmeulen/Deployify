using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Interfaces;

namespace Deployify.Target.NomadConsul;

/// <summary>One registered instance of a service in Consul, from GET /v1/health/service/:name.</summary>
/// <param name="ServiceId">The instance's ID; Nomad puts the allocation's ID in it.</param>
/// <param name="Passing">Every check of the instance (and of its node) passes.</param>
public sealed record ConsulInstance(string ServiceId, bool Passing);

/// <summary>
/// The Consul half of the Nomad + Consul health gate. Once Nomad calls a job version healthy, a
/// service that registers a Consul check must also pass it in Consul, on every running allocation
/// of that version: the instances of the version being replaced, which pass too, don't count.
/// </summary>
public static class ConsulHealthGate
{
    /// <summary>True when the job (GET /v1/job/:id JSON) registers <paramref name="service"/> with a check.</summary>
    public static bool RegistersCheck(string jobJson, string service)
    {
        using var doc = JsonDocument.Parse(jobJson);
        if (!doc.RootElement.TryGetProperty("TaskGroups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        return groups.EnumerateArray()
            .Where(g => g.TryGetProperty("Services", out var s) && s.ValueKind == JsonValueKind.Array)
            .SelectMany(g => g.GetProperty("Services").EnumerateArray())
            .Any(s => Str(s, "Name") == service &&
                      s.TryGetProperty("Checks", out var checks) && checks.ValueKind == JsonValueKind.Array &&
                      checks.GetArrayLength() > 0);
    }

    /// <summary>The IDs of the running allocations of job version <paramref name="version"/> (GET /v1/job/:id/allocations JSON).</summary>
    public static IReadOnlyList<string> RunningAllocations(string allocationsJson, long version)
    {
        using var doc = JsonDocument.Parse(allocationsJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. doc.RootElement.EnumerateArray()
                .Where(a => a.TryGetProperty("JobVersion", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt64() == version &&
                            Str(a, "ClientStatus") == "running" && Str(a, "DesiredStatus") == "run")
                .Select(a => Str(a, "ID"))
                .OfType<string>()
        ];
    }

    /// <summary>
    /// <paramref name="nomad"/> when every one of <paramref name="allocations"/> has a passing
    /// instance in Consul; otherwise still progressing, with how many do.
    /// </summary>
    public static HealthObservation Evaluate(
        HealthObservation nomad, IReadOnlyList<string> allocations, IReadOnlyList<ConsulInstance> instances, string service)
    {
        if (allocations.Count == 0)
        {
            return nomad;
        }

        var passing = allocations.Count(a => instances.Any(i => i.Passing && i.ServiceId.Contains(a, StringComparison.Ordinal)));
        return passing == allocations.Count
            ? nomad
            : HealthObservation.Progressing(
                $"{nomad.Detail}; {passing}/{allocations.Count} allocation(s) of the new version passing {service}'s Consul check");
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
