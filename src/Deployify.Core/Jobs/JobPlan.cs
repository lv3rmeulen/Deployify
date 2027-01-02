using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Deployments;
using Deployify.Core.Models;

namespace Deployify.Core.Jobs;

/// <summary>One job, with what has to happen before it.</summary>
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

    /// <summary>A scheduled job's cron expression; null for a run-once job.</summary>
    public string? Schedule { get; init; }

    /// <summary>How long the job may run (<c>JobTimeoutSeconds</c>).</summary>
    public TimeSpan Timeout { get; init; } = JobPlan.DefaultTimeout;
}

/// <summary>
/// How the manifest's run-once jobs fit into an apply. Apply deploys
/// <see cref="Prerequisites"/> first (waiting for them to be healthy), then runs
/// <see cref="Jobs"/> in order, each to completion, then deploys everything else. A failed job
/// stops the apply before the services that come after it. The <see cref="Scheduled"/> jobs are deployed at the end.
/// </summary>
public sealed class JobPlan
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>For one run of a scheduled job. Nobody waits for it, so it gets more time.</summary>
    public static readonly TimeSpan DefaultScheduledTimeout = TimeSpan.FromMinutes(30);

    public static readonly JobPlan Empty = new([], [], [], []);

    private JobPlan(
        IReadOnlyList<PlannedJob> jobs, IReadOnlyList<PlannedJob> scheduled, IReadOnlyList<string> prerequisites,
        IReadOnlyList<ManifestDiagnostic> problems)
    {
        Jobs = jobs;
        Scheduled = scheduled;
        Prerequisites = prerequisites;
        Problems = problems;
    }

    /// <summary>The run-once jobs in the order they run.</summary>
    public IReadOnlyList<PlannedJob> Jobs { get; }

    /// <summary>
    /// The scheduled jobs, by name. Apply deploys them last, so a deploy that fails or is rolled back leaves the
    /// versions that were running on their schedule.
    /// </summary>
    public IReadOnlyList<PlannedJob> Scheduled { get; }

    /// <summary>Services deployed before the jobs: everything any job needs. Sorted by name.</summary>
    public IReadOnlyList<string> Prerequisites { get; }

    /// <summary>Errors that stop a deploy: an impossible order, or a job that can't run.</summary>
    public IReadOnlyList<ManifestDiagnostic> Problems { get; }

    /// <summary>Whether apply runs jobs; it says nothing about <see cref="Scheduled"/> ones.</summary>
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

            if (over.Schedule is not null && !resources.ContainsKey(name))
            {
                problems.Add(new(name, null, ManifestDiagnosticSeverity.Warning,
                    $"serviceOverrides.{name}.schedule is set, but '{name}' isn't in the manifest; remove the setting."));
            }
            else if (over.Schedule is not null && over.RunOnce is { } runOnce)
            {
                problems.Add(new(name, null, ManifestDiagnosticSeverity.Error,
                    $"serviceOverrides.{name} has both a schedule and runOnce: {(runOnce ? "true" : "false")}. Keep the one you mean."));
            }
        }

        // A job of Aspire's own that nothing says when to run: as a service it would start over each time it ends.
        foreach (var (name, resource) in resources.Where(kv => !kv.Value.IsJob && ResourceTypes.IsRunnable(kv.Value)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (ContainerAppJobs.TriggerOf(resource, config) is { } trigger && config.ServiceOverrides.GetValueOrDefault(name)?.RunOnce is null)
            {
                problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                    $"The AppHost deploys '{name}' as a Container Apps job (PublishAsAzureContainerAppJob) that " +
                    (trigger == ContainerAppJobs.Manual ? "is started by hand" : "starts on something else than a schedule") + ", which Deployify can't deploy. " +
                    $"Set serviceOverrides.{name}.runOnce to true to run it on every apply, or to false to deploy it as a service that keeps running, " +
                    $"or serviceOverrides.{name}.schedule to a cron expression."));
            }
        }

        if (jobNames.Count == 0)
        {
            return problems.Count == 0 ? Empty : new JobPlan([], [], [], problems);
        }

        var jobs = jobNames.ToHashSet(StringComparer.Ordinal);
        foreach (var name in jobNames.Where(n => !ResourceTypes.IsRunnable(resources[n])))
        {
            var resource = resources[name];
            problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                $"'{name}' ({resource.Type}) is a {KindOf(name)} ({Origin(name, config, manifest)}), but it has nothing to run: " +
                "only projects and containers with an image or a Dockerfile build can run as jobs."));
        }

        // A service that uses a job would be left pointing at something that isn't running.
        foreach (var (name, resource) in resources.Where(kv => kv.Value.IsDeployable).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var job in Direct(resource).Where(jobs.Contains))
            {
                problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                    $"'{name}' uses '{job}', which is a {KindOf(job)} ({Origin(job, config, manifest)}) and isn't running after apply. " +
                    $"Remove the reference, or set serviceOverrides.{job}.runOnce to false to deploy '{job}' as a service."));
            }
        }

        // Nothing can wait for a job that runs when its time comes.
        foreach (var name in jobNames.Where(n => resources[n].JobSchedule is not null))
        {
            var resource = resources[name];
            if (CronSchedule.Problem(resource.JobSchedule!) is { } wrong)
            {
                problems.Add(new(name, resource.Type, ManifestDiagnosticSeverity.Error,
                    $"The schedule '{resource.JobSchedule}' of '{name}' ({Origin(name, config, manifest)}) isn't a cron expression: {wrong}."));
            }

            foreach (var (waiting, other) in resources.Where(kv => kv.Key != name && (
                         JobAnnotations.Names(kv.Value, JobAnnotations.WaitsForCompletion).Contains(name) ||
                         (kv.Value.IsJob && Direct(kv.Value).Contains(name)))).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                problems.Add(new(waiting, other.Type, ManifestDiagnosticSeverity.Error,
                    $"'{waiting}' waits for or uses '{name}', which runs on a schedule ({Origin(name, config, manifest)}), not during apply. " +
                    $"Remove that from the AppHost, or set serviceOverrides.{name}.runOnce to true to run it on every apply instead."));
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
            var schedule = resources[job].JobSchedule;
            planned[job] = new PlannedJob
            {
                Name = job,
                Needs = [.. needs],
                After = [.. after],
                WaitedOnBy = [.. resources
                    .Where(kv => kv.Key != job && JobAnnotations.Names(kv.Value, JobAnnotations.WaitsForCompletion).Contains(job))
                    .Select(kv => kv.Key).Order(StringComparer.Ordinal)],
                Schedule = schedule,
                Timeout = over?.JobTimeoutSeconds is > 0 and var seconds ? TimeSpan.FromSeconds(seconds)
                    : schedule is null ? DefaultTimeout : DefaultScheduledTimeout
            };
        }

        // Scheduled jobs come last, when everything they could need runs. They take no part in the order.
        var scheduled = planned.Values.Where(j => j.Schedule is not null).OrderBy(j => j.Name, StringComparer.Ordinal).ToList();
        foreach (var job in scheduled)
        {
            planned.Remove(job.Name);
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
            var next = planned.Values.Where(j => !done.Contains(j.Name) && j.After.All(a => done.Contains(a) || !planned.ContainsKey(a))).ToList();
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

        return new JobPlan(order, scheduled, [.. prerequisites], problems);

        string KindOf(string name) => resources[name].JobSchedule is null ? "run-once job" : "scheduled job";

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
    private static string Origin(string name, EnvironmentConfig config, AspireManifest manifest)
        => config.ServiceOverrides.TryGetValue(name, out var o) && o.RunOnce == true
            ? $"serviceOverrides.{name}.runOnce"
            : o?.Schedule is not null ? $"serviceOverrides.{name}.schedule"
            : manifest.Resources.GetValueOrDefault(name) is { JobSchedule: { } schedule } job
                ? (schedule == ContainerAppJobs.ScheduleOf(job, config)?.Trim() ? "PublishAsScheduledAzureContainerAppJob" : "WithDeployifySchedule") + " in the AppHost"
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

    /// <summary>"cleanup (0 3 * * * UTC)", one line per scheduled job, for plan output.</summary>
    public IEnumerable<string> DescribeScheduled() => Scheduled.Select(j => $"{j.Name} ({j.Schedule} UTC)");
}
