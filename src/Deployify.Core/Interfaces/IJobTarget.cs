using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Core.Interfaces;

/// <summary>
/// Optional capability of an <see cref="IDeploymentTarget"/>: run a run-once job (a database
/// migration) to completion during apply. Core decides when: after the services the job needs
/// are deployed and healthy, before the rest. The target only starts the job on its platform and
/// waits for it to exit. A target without it can't deploy a manifest that has jobs.
/// </summary>
public interface IJobTarget
{
    /// <summary>
    /// Runs <see cref="JobRunRequest.Job"/> once and waits until it exits or
    /// <see cref="JobRunRequest.Timeout"/> passes (then stops it, if the platform can). A job
    /// that runs again on the next apply must be safe to run more than once; the target doesn't
    /// keep it running or restart it after it succeeds.
    /// </summary>
    Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default);
}

/// <summary>One run of one job.</summary>
public sealed class JobRunRequest
{
    /// <summary>
    /// The manifest with <see cref="Job"/> as an ordinary workload (see
    /// <c>AspireManifestJobExtensions.ForJob</c>), so the target's generator produces its spec
    /// like a service's: image, environment, secrets, references resolved.
    /// </summary>
    public required AspireManifest Manifest { get; init; }

    public required EnvironmentConfig Config { get; init; }

    /// <summary>Where plan wrote the artifacts; the target may write the job's spec here.</summary>
    public required string OutputDirectory { get; init; }

    public required string Job { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Progress lines, e.g. "started execution migrations-x7k2p".</summary>
    public Action<string>? OnProgress { get; init; }
}

/// <summary>How a job run ended.</summary>
public sealed class JobRunResult
{
    public bool Success { get; init; }

    /// <summary>The platform's name for this run (a Kubernetes Job, an ECS task ARN), when there is one.</summary>
    public string? RunId { get; init; }

    /// <summary>Why it failed (exit code, timeout, platform error), or a short note on success.</summary>
    public string? Detail { get; init; }

    /// <summary>The last lines of the job's output, when the target could read them.</summary>
    public string? Logs { get; init; }

    public static JobRunResult Succeeded(string? runId, string? detail = null, string? logs = null)
        => new() { Success = true, RunId = runId, Detail = detail, Logs = logs };

    public static JobRunResult Failed(string detail, string? runId = null, string? logs = null)
        => new() { Success = false, RunId = runId, Detail = detail, Logs = logs };
}
