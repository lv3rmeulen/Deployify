using System;
using System.Linq;

namespace Deployify.Target.Helm;

/// <summary>
/// Helm-specific settings stored under targetConfig["helm"] in deployify-state.json. The
/// cluster, namespaces and resources come from targetConfig["kubernetes"], shared with the
/// Kubernetes target.
/// </summary>
public sealed class HelmTargetConfig
{
    /// <summary>Version written to each chart's Chart.yaml.</summary>
    public string ChartVersion { get; set; } = Kubernetes.HelmChartWriter.DefaultChartVersion;

    /// <summary>
    /// Add a hash of each chart's contents to its version as semver build metadata
    /// (<c>0.1.0+3f2a9c1d04be</c>), so <c>helm history</c> tells apart revisions whose chart changed.
    /// </summary>
    public bool ChartVersionFromContent { get; set; }

    /// <summary>Release revisions Helm keeps per service (<c>--history-max</c>); 0 keeps all.</summary>
    public int HistoryMax { get; set; } = 10;

    /// <summary>
    /// Pass <c>--wait</c> to <c>helm upgrade</c>, so a plain apply (without the health gate)
    /// only returns once the release's resources are ready.
    /// </summary>
    public bool Wait { get; set; }

    /// <summary>How long Helm waits for one operation (<c>--timeout</c>), e.g. "5m".</summary>
    public string Timeout { get; set; } = "5m";

    /// <summary>Helm's own <c>--timeout</c> when none is passed.</summary>
    internal static readonly TimeSpan HelmDefaultTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest one of Deployify's helm operations can run: <see cref="Timeout"/> with
    /// <see cref="Wait"/> (the only time Deployify passes <c>--timeout</c>), otherwise Helm's default
    /// of five minutes. A pending revision older than this can't belong to a helm still at work.
    /// </summary>
    internal TimeSpan OperationTimeout
        => Wait && TryParseDuration(Timeout, out var timeout) ? timeout : HelmDefaultTimeout;

    /// <summary>
    /// Reads a Go duration as Helm takes it, such as <c>5m</c>, <c>90s</c> or <c>1h30m</c>: numbers
    /// (decimals allowed), each with one of the units h, m, s, ms, us (or µs) and ns.
    /// </summary>
    internal static bool TryParseDuration(string? text, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (text == "0")
        {
            return true;
        }

        var parts = System.Text.RegularExpressions.Regex.Matches(text, @"(\d+(?:\.\d+)?)(ns|us|µs|ms|h|m|s)");
        if (parts.Sum(p => p.Length) != text.Length || parts.Count == 0)
        {
            return false;
        }

        var ticks = 0.0;
        foreach (System.Text.RegularExpressions.Match part in parts)
        {
            var value = double.Parse(part.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            ticks += value * part.Groups[2].Value switch
            {
                "h" => TimeSpan.TicksPerHour,
                "m" => TimeSpan.TicksPerMinute,
                "s" => TimeSpan.TicksPerSecond,
                "ms" => TimeSpan.TicksPerMillisecond,
                "us" or "µs" => TimeSpan.TicksPerMicrosecond,
                _ => TimeSpan.TicksPerMicrosecond / 1000.0
            };
        }

        duration = TimeSpan.FromTicks((long)ticks);
        return true;
    }
}
