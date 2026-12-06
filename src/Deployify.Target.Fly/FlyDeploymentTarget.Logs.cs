using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;

namespace Deployify.Target.Fly;

// deployify logs: the app's logs through Fly's logs API, the one `fly logs --no-tail` polls.
public sealed partial class FlyDeploymentTarget
{
    /// <summary>How often following asks for new lines.</summary>
    internal TimeSpan LogPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var name = cfg.NameOf(query.Service);
        var (app, _) = await api.FindAppAsync(name, ct);
        if (app is null)
        {
            throw new ServiceLogsException(
                $"There is no Fly app '{name}' for '{query.Service}'. Is it deployed to this environment? " +
                "(Managed Postgres has no logs here.)");
        }

        // The first page is the most recent lines Fly keeps; the token then follows from there.
        var (entries, token) = await api.GetLogsAsync(name, "", ct);
        var existing = entries
            .Where(e => query.Since is not { } since || e.Timestamp is null || e.Timestamp >= since)
            .OrderBy(e => e.Timestamp ?? DateTimeOffset.MinValue)
            .ToList();
        if (query.Tail is { } tail)
        {
            existing = existing.Skip(Math.Max(0, existing.Count - tail)).ToList();
        }

        foreach (var entry in existing)
        {
            yield return ToLine(entry);
        }

        if (!query.Follow)
        {
            yield break;
        }

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(LogPollInterval, ct);
            (entries, token) = await api.GetLogsAsync(name, token, ct);
            foreach (var entry in entries.OrderBy(e => e.Timestamp ?? DateTimeOffset.MinValue))
            {
                yield return ToLine(entry);
            }
        }
    }

    internal static ServiceLogLine ToLine(FlyLogEntry entry) => new()
    {
        Text = entry.Message.TrimEnd('\r', '\n'),
        Timestamp = entry.Timestamp,
        Instance = entry.Region is { Length: > 0 } region && entry.Instance is { Length: > 0 } instance ? $"{instance} ({region})" : entry.Instance,
        IsError = entry.Level is "error" or "fatal" or "crit"
    };
}
