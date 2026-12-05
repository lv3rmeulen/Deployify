using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;

namespace Deployify.Target.Railway;

/// <summary>
/// <c>deployify logs</c>: the run logs of a service's latest deployment. Following polls Railway
/// for lines newer than the last one read, and moves on to a new deployment when one replaces it.
/// </summary>
public sealed partial class RailwayDeploymentTarget : IServiceLogSource
{
    /// <summary>The most lines one request asks Railway for.</summary>
    internal const int MaxLogLines = 5000;

    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var cfg = RailwayTargetConfig.From(config);
        var (api, scope) = await ResolveAsync(cfg, ct);
        if (scope.EnvironmentId is not { } envId)
        {
            throw new ServiceLogsException($"Railway environment '{scope.EnvironmentName}' doesn't exist yet. Is the app deployed?");
        }

        var deployment = await LatestDeploymentAsync(api, envId, query.Service, ct)
                         ?? throw new ServiceLogsException(
                             $"'{query.Service}' has no deployment in Railway environment '{scope.EnvironmentName}'. Is it deployed there?");

        // Where to start: Since, or now when only new lines are wanted.
        DateTimeOffset? since = query.Since ?? (query.Tail == 0 ? Now() : null);
        var last = DateTimeOffset.MinValue;
        var seenAtLast = new HashSet<string>(StringComparer.Ordinal);

        var first = await api.GetDeploymentLogsAsync(deployment, since, Math.Min(query.Tail is > 0 ? query.Tail.Value : MaxLogLines, MaxLogLines), ct);
        foreach (var line in first.TakeLast(query.Tail is > 0 ? query.Tail.Value : int.MaxValue))
        {
            if (query.Tail == 0 || !Keep(line, ref last, seenAtLast))
            {
                continue;
            }

            yield return ToLine(line);
        }

        if (query.Tail == 0)
        {
            foreach (var line in first)
            {
                Keep(line, ref last, seenAtLast);
            }
        }

        if (!query.Follow)
        {
            yield break;
        }

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(PollInterval, ct);

            // A new deployment replaces the one being followed: carry on with its lines.
            if (await LatestDeploymentAsync(api, envId, query.Service, ct) is { } current && current != deployment)
            {
                deployment = current;
            }

            var start = last == DateTimeOffset.MinValue ? since : last;
            foreach (var line in await api.GetDeploymentLogsAsync(deployment, start, MaxLogLines, ct))
            {
                if (Keep(line, ref last, seenAtLast))
                {
                    yield return ToLine(line);
                }
            }
        }
    }

    private static async Task<string?> LatestDeploymentAsync(IRailwayApi api, string envId, string service, CancellationToken ct)
        => (await api.ListLatestDeploymentsAsync(envId, ct)).FirstOrDefault(d => d.ServiceName == service)?.DeploymentId;

    /// <summary>
    /// True for a line not seen yet. Lines come back from the last timestamp read on, inclusive,
    /// so lines with that exact timestamp are told apart by their text.
    /// </summary>
    private static bool Keep(RailwayLogLine line, ref DateTimeOffset last, HashSet<string> seenAtLast)
    {
        if (line.Timestamp is not { } at)
        {
            return true;
        }

        if (at < last)
        {
            return false;
        }

        if (at > last)
        {
            last = at;
            seenAtLast.Clear();
        }

        return seenAtLast.Add(line.Instance + "\u0000" + line.Message);
    }

    private static ServiceLogLine ToLine(RailwayLogLine line) => new()
    {
        Text = line.Message.TrimEnd('\r', '\n'),
        Instance = line.Instance,
        Timestamp = line.Timestamp,
        IsError = string.Equals(line.Severity, "error", StringComparison.OrdinalIgnoreCase)
    };
}
