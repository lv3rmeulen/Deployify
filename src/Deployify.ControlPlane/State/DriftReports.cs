using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.State;

/// <summary>One environment's result from the control plane's own <c>deployify drift</c> run.</summary>
public sealed record DriftReport(string Environment, string Status, DateTimeOffset CheckedAt,
    IReadOnlyList<DriftEntryView> Entries, string? Reason);

/// <summary>The results of the last drift check the control plane ran.</summary>
public sealed class DriftReports
{
    private readonly ConcurrentDictionary<string, DriftReport> _reports = new(StringComparer.OrdinalIgnoreCase);

    public DateTimeOffset? LastRun { get; private set; }

    public DriftReport? Get(string environment) => _reports.GetValueOrDefault(environment);

    public void Set(IEnumerable<DriftReport> reports, DateTimeOffset at)
    {
        foreach (var report in reports)
        {
            _reports[report.Environment] = report;
        }

        LastRun = at;
    }
}

/// <summary>
/// Runs <c>deployify drift --all --no-notify</c> every <see cref="ControlPlaneOptions.DriftCheckInterval"/>,
/// for the details of what drifted. Off unless that is set. <c>--no-notify</c> sends no alerts and
/// leaves the status your own scheduled checks record alone, so they keep alerting as before.
/// </summary>
public sealed class DriftChecker(
    IDeployifyCli cli,
    DriftReports reports,
    StateRefresher refresher,
    IOptions<ControlPlaneOptions> options,
    TimeProvider time,
    ILogger<DriftChecker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.Value.DriftCheckInterval is not { } interval || interval <= TimeSpan.Zero)
        {
            return;
        }

        using var timer = new PeriodicTimer(interval, time);
        do
        {
            await CheckAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            var result = await cli.RunAsync(CliCommands.DriftCheck, ct: ct);
            if (CliCommands.Envelope(result.Stdout) is not { } envelope)
            {
                logger.LogWarning("deployify drift printed no JSON (exit code {ExitCode}): {Error}", result.ExitCode, result.Stderr.Trim());
                return;
            }

            var now = time.GetUtcNow();
            reports.Set(CliCommands.DriftReports(envelope, now), now);
            refresher.RequestRefresh();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The drift check failed");
        }
    }
}
