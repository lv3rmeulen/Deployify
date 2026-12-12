using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Deployments;
using Deployify.Core.Models;

namespace Deployify.Core.Jobs;

/// <summary>One run-once job, with what has to happen before it.</summary>
public sealed class PlannedJob
{
    public required string Name { get; init; }

    /// <summary>
    /// The services that must be deployed and healthy before the job starts: those it uses
    /// (references, <c>WaitFor</c>) and, in turn, the services they use. Sorted by name.
    /// </summary>
    public IReadOnlyList<string> Needs { get; init; } = [];

    /// <summary>Jobs that must complete before this one starts, by name.</summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>Resources the AppHost has wait for this job with <c>WaitForCompletion</c>.</summary>
    public IReadOnlyList<string> WaitedOnBy { get; init; } = [];

    /// <summary>How long the job may run before apply stops (<c>JobTimeoutSeconds</c>).</summary>
    public TimeSpan Timeout { get; init; } = JobPlan.DefaultTimeout;
}

/// <summary>
/// How the manifest's run-once jobs fit into an apply. Apply deploys
/// <see cref="Prerequisites"/> first (waiting for them to be healthy), then runs
/// <see cref="Jobs"/> in order, each to completion, then deploys everything else. A failed job
/// stops the apply before the services that come after it.
/// </summary>
public sealed class JobPlan
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    public static readonly JobPlan Empty = new([], [], []);

    private JobPlan(IReadOnlyList<PlannedJob> jobs, IReadOnlyList<string> prerequisites, IReadOnlyList<ManifestDiagnostic> problems)
    {
        Jobs = jobs;
        Prerequisites = prerequisites;
        Problems = problems;
    }

    /// <summary>The jobs in the order they run.</summary>
    public IReadOnlyList<PlannedJob> Jobs { get; }

    /// <summary>Services deployed before the jobs: everything any job needs. Sorted by name.</summary>
    public IReadOnlyList<string> Prerequisites { get; }

    /// <summary>Errors that stop a deploy: an impossible order, or a job that can't run.</summary>
    public IReadOnlyList<ManifestDiagnostic> Problems { get; }

    public bool HasJobs => Jobs.Count > 0;

    /// <summary>
    /// Works out the run order of the jobs <see cref="AspireManifestJobExtensions.WithJobs"/>
    /// marked in <paramref name="manifest"/>.
    /// </summary>
    public static JobPlan Build(AspireManifest manifest, EnvironmentConfig config)
    {
        var resources = manifest.Resources;
        var problems = new List<ManifestDiagnostic>();
        var jobNames = resources.Where(kv => kv.Value.IsJob).Select(kv => kv.Key).Order(StringComparer.Ordinal).ToList();

        foreach (var (name, over) in config.ServiceOverrides.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (over.RunOnce == true && !resources.ContainsKey(name))
            {
                problems.Add(new(name, null, ManifestDiagnosticSeverity.Warning,
                    $"serviceOverrides.{name}.runOnce is set, but '{name}' isn't in the manifest; remove the setting."));
            }
        }

        if (jobNames.Count == 0)
        {
            return problems.Count == 0 ? Empty : new JobPlan([], [], problems);
        }

        var jobs = jobNames.ToHashSet(StringComparer.Ordinal);
        foreach (var name in jobNames.Where(n => !ResourceTypes.IsRunnable(resources[n])))
        {
            var resource = resources[name];
            problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                $"'{name}' ({resource.Type}) is a run-once job ({Origin(name, config)}), but it has nothing to run: " +
                "only projects and containers with an image or a Dockerfile build can run as jobs."));
        }

        // A service that uses a job would be left pointing at something that isn't running.
        foreach (var (name, resource) in resources.Where(kv => kv.Value.IsDeployable).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var job in Direct(resource).Where(jobs.Contains))
            {
                problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                    $"'{name}' uses '{job}', which is a run-once job ({Origin(job, config)}) and isn't running after apply. " +
                    $"Remove the reference, or set serviceOverrides.{job}.runOnce to false to deploy '{job}' as a service."));
            }
        }

        var planned = new Dictionary<string, PlannedJob>(StringComparer.Ordinal);
        foreach (var job in jobNames)
        {
            var needs = new SortedSet<string>(StringComparer.Ordinal);
            var after = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var dep in Direct(resources[job]).Concat(JobAnnotations.Names(resources[job], JobAnnotations.WaitsForCompletion)))
            {
                if (jobs.Contains(dep))
                {
                    if (dep != job)
                    {
                        after.Add(dep);
                    }
                }
                else
                {
                    CollectNeeds(dep, needs, []);
                }
            }

            config.ServiceOverrides.TryGetValue(job, out var over);
            planned[job] = new PlannedJob
            {
                Name = job,
                Needs = [.. needs],
                After = [.. after],
                WaitedOnBy = [.. resources
                    .Where(kv => kv.Key != job && JobAnnotations.Names(kv.Value, JobAnnotations.WaitsForCompletion).Contains(job))
                    .Select(kv => kv.Key).Order(StringComparer.Ordinal)],
                Timeout = over?.JobTimeoutSeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : DefaultTimeout
            };
        }

        // A service the jobs need can't itself wait for a job: it would have to run both before and after it.
        var prerequisites = new SortedSet<string>(planned.Values.SelectMany(j => j.Needs), StringComparer.Ordinal);
        foreach (var service in prerequisites)
        {
            foreach (var job in JobAnnotations.Names(resources[service], JobAnnotations.WaitsForCompletion).Where(jobs.Contains))
            {
                var users = planned.Values.Where(j => j.Needs.Contains(service)).Select(j => $"'{j.Name}'");
                problems.Add(new(service, resources[service].Type, ManifestDiagnosticSeverity.Error,
                    $"'{service}' waits for job '{job}' to complete, but job(s) {string.Join(", ", users)} need '{service}' " +
                    "running first. Remove one of the two, so the order can be worked out."));
            }
        }

        var order = new List<PlannedJob>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (done.Count < planned.Count)
        {
            var next = planned.Values.Where(j => !done.Contains(j.Name) && j.After.All(done.Contains)).ToList();
            if (next.Count == 0)
            {
                var cycle = planned.Keys.Where(k => !done.Contains(k)).Order(StringComparer.Ordinal).ToList();
                problems.Add(new(cycle[0], resources[cycle[0]].Type, ManifestDiagnosticSeverity.Error,
                    $"Jobs {string.Join(", ", cycle.Select(c => $"'{c}'"))} wait for each other to complete, so none of them can run first."));
                order.AddRange(cycle.Select(c => planned[c]));
                break;
            }

            order.AddRange(next);
            done.UnionWith(next.Select(j => j.Name));
        }

        return new JobPlan(order, [.. prerequisites], problems);

        // What a resource uses directly: references (workloads, filled in from placeholders) and
        // the resources it waits for to start or be healthy.
        IEnumerable<string> Direct(AspireResource resource)
            => (resource.References ?? []).Select(r => r.Name)
                .Concat(JobAnnotations.Names(resource, JobAnnotations.WaitsFor))
                .Select(ToWorkload)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal);

        // A wait on a child resource (a database) is a wait on the server that runs it.
        string? ToWorkload(string name)
        {
            for (var i = 0; i < 8 && resources.TryGetValue(name, out var r); i++)
            {
                if (r.IsDeployable || r.IsJob)
                {
                    return name;
                }

                if (r.Parent is null)
                {
                    return null;
                }

                name = r.Parent;
            }

            return null;
        }

        void CollectNeeds(string service, ISet<string> needs, HashSet<string> path)
        {
            if (!resources.TryGetValue(service, out var resource) || !resource.IsDeployable || !needs.Add(service) || !path.Add(service))
            {
                return;
            }

            foreach (var dep in Direct(resource).Where(d => !jobs.Contains(d)))
            {
                CollectNeeds(dep, needs, path);
            }
        }
    }

    /// <summary>Where a job comes from, for messages.</summary>
    private static string Origin(string name, EnvironmentConfig config)
        => config.ServiceOverrides.TryGetValue(name, out var o) && o.RunOnce == true
            ? $"serviceOverrides.{name}.runOnce"
            : "the AppHost waits for it with WaitForCompletion";

    /// <summary>"migrations (after postgres)", one line per job, for plan output.</summary>
    public IEnumerable<string> Describe()
        => Jobs.Select(j =>
        {
            var parts = new List<string>();
            if (j.Needs.Count > 0)
            {
                parts.Add($"after {string.Join(", ", j.Needs)}");
            }

            if (j.After.Count > 0)
            {
                parts.Add($"after job {string.Join(", ", j.After)}");
            }

            parts.Add(j.WaitedOnBy.Count > 0 ? $"before {string.Join(", ", j.WaitedOnBy)}" : "before the other services");
            return $"{j.Name} ({string.Join("; ", parts)})";
        });
}
