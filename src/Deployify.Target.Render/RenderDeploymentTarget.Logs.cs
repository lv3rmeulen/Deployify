using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;

namespace Deployify.Target.Render;

// deployify logs: the service's application logs through Render's logs API.
public sealed partial class RenderDeploymentTarget
{
    private const int LogPageSize = 100;

    /// <summary>How often following asks for new lines.</summary>
    internal TimeSpan LogPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var cfg = RenderTargetConfig.From(config);
        var api = Api(cfg);
        var ownerId = await ResolveOwnerAsync(api, cfg, ct);
        var environment = await FindEnvironmentAsync(api, cfg, ownerId, ct)
                          ?? throw new ServiceLogsException(
                              $"Render project '{cfg.Project}' has no environment '{cfg.EffectiveEnvironment}'. Is this environment deployed?");
        var name = cfg.NameOf(query.Service);
        var service = (await api.ListServicesAsync(ownerId, environment.Id, ct)).FirstOrDefault(s => s.Name == name)
                      ?? throw new ServiceLogsException(
                          $"There is no Render service '{name}' for '{query.Service}' in {cfg.Project}/{cfg.EffectiveEnvironment}. " +
                          "Is it deployed to this environment? (Databases have no application logs here.)");

        // Existing lines: newest first from the API, so read backward and turn them around.
        var existing = new List<RenderLog>();
        if (query.Tail is not 0)
        {
            DateTimeOffset? end = null;
            while (true)
            {
                var want = query.Tail is { } tail ? Math.Min(LogPageSize, tail - existing.Count) : LogPageSize;
                var page = await api.ListLogsAsync(new RenderLogQuery(ownerId, [service.Id], query.Since, end, Backward: true, want), ct);
                existing.AddRange(page.Logs);
                if (!page.HasMore || page.NextEndTime is null || page.Logs.Count == 0 ||
                    (query.Tail is { } t && existing.Count >= t))
                {
                    break;
                }

                end = page.NextEndTime;
            }
        }

        existing.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        var last = query.Since ?? DateTimeOffset.UtcNow;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var log in existing)
        {
            Remember(log);
            yield return ToLine(log);
        }

        if (!query.Follow)
        {
            yield break;
        }

        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(LogPollInterval, ct);
            var start = last;
            while (true)
            {
                var page = await api.ListLogsAsync(new RenderLogQuery(ownerId, [service.Id], start, null, Backward: false, LogPageSize), ct);
                foreach (var log in page.Logs.Where(l => !seen.Contains(l.Id) && l.Timestamp >= last).OrderBy(l => l.Timestamp))
                {
                    Remember(log);
                    yield return ToLine(log);
                }

                if (!page.HasMore || page.NextStartTime is null)
                {
                    break;
                }

                start = page.NextStartTime.Value;
            }
        }

        void Remember(RenderLog log)
        {
            // Lines in the same instant as the newest one could come again; the IDs tell them apart.
            if (log.Timestamp > last)
            {
                seen.Clear();
                last = log.Timestamp;
            }

            if (log.Id.Length > 0)
            {
                seen.Add(log.Id);
            }
        }
    }

    internal static ServiceLogLine ToLine(RenderLog log) => new()
    {
        Text = log.Message.TrimEnd('\r', '\n'),
        Timestamp = log.Timestamp == DateTimeOffset.MinValue ? null : log.Timestamp,
        Instance = log.Instance,
        IsError = log.Level is "error" or "fatal"
    };
}
