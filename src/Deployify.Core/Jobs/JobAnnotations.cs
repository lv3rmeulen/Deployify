using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Models;

namespace Deployify.Core.Jobs;

/// <summary>
/// The annotations Deployify puts on manifest resources for jobs, run-once and scheduled. They are Deployify's
/// own (<c>deployify.io/</c>), set when the manifest is loaded, and kept in the manifest Deployify
/// records, so a manifest read back from state still knows its jobs.
/// </summary>
public static class JobAnnotations
{
    /// <summary><c>"true"</c> on a resource that runs to completion (once per apply, or on a <see cref="Schedule"/>) instead of as a service.</summary>
    public const string Job = "deployify.io/job";

    /// <summary>The cron expression of a scheduled job, next to <see cref="Job"/>.</summary>
    public const string Schedule = "deployify.io/schedule";

    /// <summary>The name of the AppHost's schedules (<c>WithDeployifySchedule</c>) in the manifest entry's <c>settings</c>.</summary>
    public const string ScheduleSetting = "schedule";

    /// <summary>Comma-separated resources this one waits for with <c>WaitForCompletion</c>.</summary>
    public const string WaitsForCompletion = "deployify.io/waits-for-completion";

    /// <summary>Comma-separated resources this one waits for with <c>WaitFor</c> or <c>WaitForStart</c>.</summary>
    public const string WaitsFor = "deployify.io/waits-for";

    /// <summary>
    /// The resource type Deployify.Hosting's <c>AddDeployify()</c> writes into the manifest: the
    /// AppHost's waits, which Aspire's manifest leaves out. It is read and removed on load.
    /// </summary>
    public const string WaitsResourceType = "deployify.v0";

    /// <summary>The names in a comma-separated annotation, or none.</summary>
    public static IReadOnlyList<string> Names(AspireResource resource, string annotation)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(annotation, out var v)
            ? [.. v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : [];
}

/// <summary>One wait from the AppHost: <see cref="Resource"/> waits for <see cref="WaitsFor"/>.</summary>
public sealed record ManifestWait(string Resource, string WaitsFor, bool ForCompletion);

public static class AspireManifestJobExtensions
{
    /// <summary>
    /// Reads the AppHost's waits from <c>deployify.v0</c> resources (removing them), records them
    /// on the resources that wait, and marks run-once jobs: resources something waits for with
    /// <c>WaitForCompletion</c>, and those <c>RunOnce</c> is true for in
    /// <paramref name="config"/>'s service overrides, less those it is false for. A resource with a schedule, from the
    /// overrides or else the AppHost (<c>WithDeployifySchedule</c>, or on Container Apps Aspire's own job), is a scheduled job, unless <c>RunOnce</c> says otherwise. Run after
    /// <see cref="AspireManifestExtensions.WithInferredReferences"/>, so jobs keep their references.
    /// </summary>
    public static AspireManifest WithJobs(this AspireManifest manifest, EnvironmentConfig config)
    {
        var waits = ReadWaits(manifest);
        var resources = manifest.Resources
            .Where(kv => kv.Value.Type != JobAnnotations.WaitsResourceType)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var jobs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var wait in waits.Where(w => w.ForCompletion && resources.ContainsKey(w.WaitsFor)))
        {
            jobs.Add(wait.WaitsFor);
        }

        foreach (var (name, over) in config.ServiceOverrides)
        {
            if (over.RunOnce == true && resources.ContainsKey(name))
            {
                jobs.Add(name);
            }
            else if (over.RunOnce == false)
            {
                jobs.Remove(name);
            }
        }

        var schedules = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, resource) in resources)
        {
            var over = config.ServiceOverrides.GetValueOrDefault(name);
            if (over?.RunOnce is null && (over?.Schedule ?? AppHostSchedule(resource) ?? ContainerAppJobs.ScheduleOf(resource, config)) is { } schedule)
            {
                jobs.Add(name);
                schedules[name] = schedule.Trim();
            }
        }

        // Annotations set by an earlier load (a manifest read back from state) are replaced.
        foreach (var name in resources.Keys.ToList())
        {
            var resource = resources[name];
            var completion = waits.Where(w => w.Resource == name && w.ForCompletion && resources.ContainsKey(w.WaitsFor))
                .Select(w => w.WaitsFor).Distinct().Order(StringComparer.Ordinal).ToList();
            var other = waits.Where(w => w.Resource == name && !w.ForCompletion && resources.ContainsKey(w.WaitsFor))
                .Select(w => w.WaitsFor).Distinct().Order(StringComparer.Ordinal).ToList();
            var isJob = jobs.Contains(name);
            var had = resource.Annotations is not null && resource.Annotations.Keys.Any(k =>
                k is JobAnnotations.Job or JobAnnotations.Schedule or JobAnnotations.WaitsFor or JobAnnotations.WaitsForCompletion);
            if (!isJob && completion.Count == 0 && other.Count == 0 && !had)
            {
                continue;
            }

            var copy = resource.Copy();
            var annotations = copy.Annotations ?? [];
            annotations.Remove(JobAnnotations.Job);
            annotations.Remove(JobAnnotations.Schedule);
            annotations.Remove(JobAnnotations.WaitsFor);
            annotations.Remove(JobAnnotations.WaitsForCompletion);
            if (isJob)
            {
                annotations[JobAnnotations.Job] = "true";
            }

            if (schedules.TryGetValue(name, out var cron))
            {
                annotations[JobAnnotations.Schedule] = cron;
            }

            if (completion.Count > 0)
            {
                annotations[JobAnnotations.WaitsForCompletion] = string.Join(",", completion);
            }

            if (other.Count > 0)
            {
                annotations[JobAnnotations.WaitsFor] = string.Join(",", other);
            }

            copy.Annotations = annotations.Count == 0 ? null : annotations;
            resources[name] = copy;
        }

        return new AspireManifest { Resources = resources, ExtensionData = manifest.ExtensionData };
    }

    /// <summary>
    /// The manifest with <paramref name="job"/> turned back into an ordinary workload (the other
    /// jobs stay jobs), so a target's generator produces its container spec like a service's.
    /// </summary>
    public static AspireManifest ForJob(this AspireManifest manifest, string job)
    {
        if (!manifest.Resources.TryGetValue(job, out var resource))
        {
            throw new ArgumentException($"'{job}' is not in the manifest.", nameof(job));
        }

        var copy = resource.Copy();
        copy.Annotations?.Remove(JobAnnotations.Job);
        copy.Annotations?.Remove(TargetSettings.Annotation(ResourceProbe.ManifestKey)); // a job serves nothing to probe
        copy.Annotations?.Remove(TargetSettings.Annotation(ResourceReplicas.ManifestKey)); // one run at a time
        var resources = new Dictionary<string, AspireResource>(manifest.Resources) { [job] = copy };
        return new AspireManifest { Resources = resources, ExtensionData = manifest.ExtensionData };
    }

    /// <summary>
    /// The manifest with every job turned back into an ordinary workload, for a target whose
    /// publish step picks what to build from its deployable resources (host and IIS packages):
    /// a job's package is built like a service's.
    /// </summary>
    public static AspireManifest WithJobsAsWorkloads(this AspireManifest manifest)
    {
        if (!manifest.Resources.Values.Any(r => r.IsJob))
        {
            return manifest;
        }

        var resources = manifest.Resources.ToDictionary(kv => kv.Key, kv =>
        {
            if (!kv.Value.IsJob)
            {
                return kv.Value;
            }

            var copy = kv.Value.Copy();
            copy.Annotations?.Remove(JobAnnotations.Job);
            return copy;
        });
        return new AspireManifest { Resources = resources, ExtensionData = manifest.ExtensionData };
    }

    /// <summary>The manifest's jobs, run-once and scheduled, by name.</summary>
    public static IReadOnlyList<string> JobNames(this AspireManifest manifest)
        => [.. manifest.Resources.Where(kv => kv.Value.IsJob).Select(kv => kv.Key).Order(StringComparer.Ordinal)];

    /// <summary>The cron expression the AppHost gives the resource, which <see cref="TargetSettings"/> put on it as JSON.</summary>
    private static string? AppHostSchedule(AspireResource resource)
        => resource.Annotations?.GetValueOrDefault(TargetSettings.Annotation(JobAnnotations.ScheduleSetting)) is { } json
            ? JsonSerializer.Deserialize<string>(json)
            : null;

    /// <summary>The waits in the manifest's <c>deployify.v0</c> resources; unreadable entries are skipped.</summary>
    internal static List<ManifestWait> ReadWaits(AspireManifest manifest)
    {
        var waits = new List<ManifestWait>();
        if (!manifest.Resources.Values.Any(r => r.Type == JobAnnotations.WaitsResourceType))
        {
            // A manifest Deployify loaded before (read back from state) carries its waits as annotations.
            foreach (var (name, resource) in manifest.Resources)
            {
                waits.AddRange(JobAnnotations.Names(resource, JobAnnotations.WaitsForCompletion).Select(t => new ManifestWait(name, t, true)));
                waits.AddRange(JobAnnotations.Names(resource, JobAnnotations.WaitsFor).Select(t => new ManifestWait(name, t, false)));
            }

            return waits;
        }

        foreach (var resource in manifest.Resources.Values.Where(r => r.Type == JobAnnotations.WaitsResourceType))
        {
            if (resource.ExtensionData is null || !resource.ExtensionData.TryGetValue("waits", out var list) ||
                list.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var w in list.EnumerateArray())
            {
                if (w.ValueKind == JsonValueKind.Object &&
                    Str(w, "resource") is { Length: > 0 } holder &&
                    Str(w, "waitsFor") is { Length: > 0 } target)
                {
                    waits.Add(new ManifestWait(holder, target, Str(w, "type") == "completion"));
                }
            }
        }

        return waits;
    }

    private static string? Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
