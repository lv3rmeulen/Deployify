using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Compose;

/// <summary>
/// Run-once jobs on Compose: the job gets a compose file of its own (<c>{output}/{job}/compose.yml</c>,
/// on the project's network, with the env and secrets a service of that name would get, but no
/// ports, no restart and no <c>depends_on</c>), and runs with <c>docker compose run --rm</c> in
/// the Compose project, so it reaches the other services by name.
/// </summary>
public sealed partial class ComposeDeploymentTarget : IJobTarget
{
    /// <summary>The time a run's container name is made from. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        if (!await CliAvailableAsync(ct))
        {
            return JobRunResult.Failed("Neither 'docker compose' nor 'docker-compose' found on PATH.");
        }

        var cfg = GetConfig(request.Config);
        var svc = (await _generator.GenerateAsync(request.Manifest, request.Config, cfg, ct)).FirstOrDefault(s => s.Name == request.Job);
        if (svc is null)
        {
            return JobRunResult.Failed($"'{request.Job}' has nothing Compose can run.");
        }

        // Started by Deployify after what it needs is up; it must not come back on its own.
        svc.RestartPolicy = "no";
        svc.DependsOn = [];
        svc.Ports = [];
        var file = await _generator.WriteServiceFileAsync(svc, request.OutputDirectory, cfg, ct);

        var runner = Runner(cfg);
        await runner.EnsureNetworkAsync(ct);
        if (cfg.Volumes.Count > 0)
        {
            await runner.EnsureVolumesAsync(cfg.Volumes.Keys, ct);
        }

        var container = $"{cfg.ProjectName}-{request.Job}-run-{Clock().UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}";
        request.OnProgress?.Invoke($"running container {container}");

        using var timeout = new CancellationTokenSource(request.Timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        ProcessResult result;
        try
        {
            result = await runner.RunOnceAsync(file, request.Job, container, Profiles(cfg), linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            await RemoveAsync(runner, container);
            return JobRunResult.Failed(
                $"still running after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min", container);
        }
        catch (OperationCanceledException)
        {
            await RemoveAsync(runner, container);
            throw;
        }

        var logs = string.Join('\n', new[] { result.Stdout, result.Stderr }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.TrimEnd()));
        return result.Ok
            ? JobRunResult.Succeeded(container)
            : JobRunResult.Failed($"exited with code {result.ExitCode}", container, logs);
    }

    private async Task RemoveAsync(ComposeRunner runner, string container)
    {
        try
        {
            await runner.RemoveContainersAsync([container], CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not remove job container {Name}: {Message}", container, ex.Message);
        }
    }
}
