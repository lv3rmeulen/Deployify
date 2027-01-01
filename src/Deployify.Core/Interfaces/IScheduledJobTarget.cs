using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Core.Interfaces;

/// <summary>
/// Optional capability of an <see cref="IDeploymentTarget"/>: put a scheduled job (a nightly clean-up) on the
/// platform, which then starts it on its own. Apply does that last, once every service is deployed and healthy, and
/// doesn't wait for a run. A target without it can't deploy a manifest that has scheduled jobs.
/// </summary>
public interface IScheduledJobTarget
{
    /// <summary>Creates the job, or updates it in place. It doesn't start a run.</summary>
    Task<JobRunResult> DeployScheduledJobAsync(ScheduledJobRequest request, CancellationToken ct = default);
}

/// <summary>One scheduled job to deploy.</summary>
public sealed class ScheduledJobRequest
{
    /// <summary>The manifest with <see cref="Job"/> as an ordinary workload, as in <see cref="JobRunRequest.Manifest"/>.</summary>
    public required AspireManifest Manifest { get; init; }

    public required EnvironmentConfig Config { get; init; }

    /// <summary>Where plan wrote the artifacts; the target may write the job's spec here.</summary>
    public required string OutputDirectory { get; init; }

    public required string Job { get; init; }

    /// <summary>When it runs: a cron expression of five fields, in UTC (see <see cref="Jobs.CronSchedule"/>).</summary>
    public required string Schedule { get; init; }

    /// <summary>How long one run may take before the platform stops it.</summary>
    public required TimeSpan Timeout { get; init; }

    /// <summary>Progress lines.</summary>
    public Action<string>? OnProgress { get; init; }
}
