using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Deployify.Core.Models;
using Deployify.Target.Nomad.Api;

namespace Deployify.Target.Nomad;

/// <summary>An HTTP probe of the AppHost (<c>WithHttpProbe</c>), on one of the job's ports.</summary>
/// <param name="Port">The label of the port.</param>
/// <param name="Https">The container itself speaks HTTPS on the port.</param>
public sealed record NomadProbe(ResourceProbe Settings, string Port, bool Https)
{
    public override string ToString() => Settings.Type == ResourceProbe.Startup
        ? $"startup: {Settings.StartSeconds().ToString(CultureInfo.InvariantCulture)}s before liveness can restart it"
        : $"{Settings.Type} {Settings.RootedPath()} on {Port}";
}

/// <summary>
/// The AppHost's probes as Nomad service checks. A readiness check never restarts the task; a liveness check does
/// (<c>check_restart</c>). Each replaces that half of the environment's check (<c>healthCheckType</c>), which does
/// both. Nomad has no startup probe: the time one gives an app counts as the least a liveness check waits.
/// </summary>
public static class NomadProbes
{
    /// <param name="label">The port label of an endpoint.</param>
    public static List<NomadProbe> Read(string service, AspireResource resource, Func<string, string> label)
        =>
        [
            .. ResourceProbe.Read(resource).Select(p => p.EndpointOf(resource) is { } endpoint
                ? new NomadProbe(p, label(endpoint.Name), endpoint.Https)
                : throw new InvalidOperationException(
                    $"The {p.Type} probe of '{service}' calls its endpoint '{p.Endpoint}', which isn't in the manifest."))
        ];

    /// <summary>Adds the probes to what <c>explain</c> says of a service, when it has any that are deployed.</summary>
    public static Dictionary<string, string> Describe(Dictionary<string, string> info, NomadTargetConfigBase cfg, IReadOnlyList<NomadProbe> probes)
    {
        if (probes.Count > 0 && cfg.RegisterServices && HealthCheckTypes.Parse(cfg.HealthCheckType) != HealthCheckTypes.None)
        {
            info["probes"] = string.Join(", ", probes);
        }

        return info;
    }

    /// <summary>True when the AppHost's probes leave nothing for the environment's check to do.</summary>
    public static bool ReplaceEnvironmentCheck(IReadOnlyList<NomadProbe> probes)
        => Has(probes, ResourceProbe.Readiness) && Has(probes, ResourceProbe.Liveness);

    /// <summary>How the environment's check restarts the task, or null when the AppHost's liveness probe does that.</summary>
    public static NomadCheckRestart? EnvironmentRestart(NomadTargetConfigBase cfg, IReadOnlyList<NomadProbe> probes)
        => Has(probes, ResourceProbe.Liveness) ? null : Restart(cfg, probes, limit: null);

    /// <summary>The readiness and liveness probes, without a port: that depends on the network the job uses.</summary>
    /// <param name="consul">The service is registered in Consul, which can count results before it changes its mind.</param>
    public static NomadServiceCheck Check(
        NomadProbe probe, NomadTargetConfigBase cfg, IReadOnlyList<NomadProbe> probes, bool consul,
        string? portLabel = null, string? addressMode = null, bool expose = false)
    {
        var settings = probe.Settings;
        var liveness = settings.Type == ResourceProbe.Liveness;
        return new NomadServiceCheck
        {
            Name = settings.Type,
            Type = "http",
            Path = settings.RootedPath(),
            // The address is the node's or the allocation's, which no certificate is issued for.
            Protocol = probe.Https ? "https" : null,
            TLSSkipVerify = probe.Https ? true : null,
            PortLabel = portLabel,
            AddressMode = addressMode,
            Expose = expose,
            Interval = settings.PeriodSeconds >= 1 ? Nanoseconds(settings.PeriodSeconds.Value) : NomadDuration.Parse(cfg.HealthCheckInterval),
            Timeout = settings.TimeoutSeconds >= 1 ? Nanoseconds(settings.TimeoutSeconds.Value) : NomadDuration.Parse(cfg.HealthCheckTimeout),
            SuccessBeforePassing = consul && !liveness && settings.SuccessThreshold > 1 ? settings.SuccessThreshold : null,
            FailuresBeforeCritical = consul && !liveness && settings.FailureThreshold > 1 ? settings.FailureThreshold : null,
            CheckRestart = liveness ? Restart(cfg, probes, settings.FailureThreshold) : null
        };
    }

    private static NomadCheckRestart Restart(NomadTargetConfigBase cfg, IReadOnlyList<NomadProbe> probes, int? limit)
    {
        var environment = JobGenerator.CheckRestart(cfg.HealthCheckGrace, cfg.Update);
        var start = probes.Where(p => p.Settings.Type == ResourceProbe.Startup).Select(p => p.Settings.StartSeconds())
            .Concat(probes.Where(p => p.Settings.Type == ResourceProbe.Liveness).Select(p => (long)(p.Settings.InitialDelaySeconds ?? 0)))
            .DefaultIfEmpty().Max();
        return new NomadCheckRestart
        {
            Limit = limit >= 1 ? limit.Value : environment.Limit,
            Grace = Math.Max(environment.Grace, Nanoseconds(start))
        };
    }

    private static bool Has(IReadOnlyList<NomadProbe> probes, string type) => probes.Any(p => p.Settings.Type == type);

    private static long Nanoseconds(long seconds) => seconds * 1_000_000_000;
}
