using System;
using System.Collections.Generic;
using System.Globalization;
using Deployify.Core.Models;

namespace Deployify.Target.Fly;

/// <summary>
/// The HTTP check of an app's Machines. A deploy waits for it, and Fly never restarts a Machine because of it, so
/// one is enough: it stands for the AppHost's readiness probe, or its next best.
/// </summary>
/// <param name="Https">The app itself speaks HTTPS on the port. Fly then doesn't check the certificate.</param>
public sealed record FlyHealthCheck(
    int Port, string Path, bool Https = false, string Interval = "15s", string Timeout = "5s", string GracePeriod = "10s")
{
    public static FlyHealthCheck? From(string app, IReadOnlyList<HttpProbe> probes, List<string> warnings)
    {
        if (HttpProbes.One(app, probes, "Fly", restarts: false, _ => true, "", warnings.Add) is not { } probe)
        {
            return null;
        }

        static string? Seconds(long? value) => value >= 1 ? value.Value.ToString(CultureInfo.InvariantCulture) + "s" : null;
        var check = new FlyHealthCheck(probe.Port, probe.Path, probe.Https);
        return check with
        {
            Interval = Seconds(probe.Settings.PeriodSeconds) ?? check.Interval,
            Timeout = Seconds(probe.Settings.TimeoutSeconds) ?? check.Timeout,
            // Fly has no startup probe; the time one gives the app is how long a failing check is ignored.
            GracePeriod = Seconds(Math.Max(probe.Settings.InitialDelaySeconds ?? 0, HttpProbes.StartSeconds(probes))) ?? check.GracePeriod
        };
    }
}
