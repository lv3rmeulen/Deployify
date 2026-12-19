using System;
using Deployify.Target.Nomad.Api;

namespace Deployify.Target.Nomad;

/// <summary>
/// The timings of every job's <c>update</c> block, as Go durations (<c>30s</c>, <c>1m30s</c>):
/// <c>"update": { "minHealthyTime": "30s", "healthyDeadline": "10m", "progressDeadline": "15m" }</c>.
/// </summary>
public sealed class NomadUpdateSettings
{
    /// <summary>How long a new allocation must stay healthy before it counts as healthy. Default 30s.</summary>
    public string MinHealthyTime { get; set; } = "30s";

    /// <summary>How long a new allocation has to become healthy before it counts as failed. Default 10m.</summary>
    public string HealthyDeadline { get; set; } = "10m";

    /// <summary>
    /// How long a deployment may go without an allocation becoming healthy before it fails (and,
    /// with <c>autoRevert</c>, Nomad goes back). <c>0</c> turns the deadline off. Default 15m.
    /// </summary>
    public string ProgressDeadline { get; set; } = "15m";

    /// <summary>
    /// The three timings in nanoseconds, as Nomad's API takes them. Throws a readable error for a
    /// duration Nomad wouldn't take, or for timings Nomad turns down together: the minimum healthy
    /// time must be shorter than the healthy deadline, which must be shorter than the progress deadline.
    /// </summary>
    public (long MinHealthyTime, long HealthyDeadline, long ProgressDeadline) ToNanoseconds()
    {
        var min = Parse(MinHealthyTime, "minHealthyTime");
        var healthy = Parse(HealthyDeadline, "healthyDeadline");
        var progress = Parse(ProgressDeadline, "progressDeadline");
        if (healthy <= 0)
        {
            throw new FormatException($"update.healthyDeadline must be longer than 0, not '{HealthyDeadline}'.");
        }

        if (min >= healthy)
        {
            throw new FormatException(
                $"update.minHealthyTime ({MinHealthyTime}) must be shorter than update.healthyDeadline ({HealthyDeadline}).");
        }

        if (progress != 0 && progress <= healthy)
        {
            throw new FormatException(
                $"update.progressDeadline ({ProgressDeadline}) must be longer than update.healthyDeadline ({HealthyDeadline}), or 0 to turn it off.");
        }

        return (min, healthy, progress);
    }

    private static long Parse(string? value, string name)
    {
        long ns;
        try
        {
            ns = NomadDuration.Parse(value ?? "");
        }
        catch (FormatException ex)
        {
            throw new FormatException($"update.{name}: {ex.Message}", ex);
        }

        return ns >= 0 ? ns : throw new FormatException($"update.{name} can't be negative ('{value}').");
    }
}
