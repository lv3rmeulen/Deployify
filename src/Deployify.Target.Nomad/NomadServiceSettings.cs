using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>CPU and memory for one task: a service's own, or its Dapr sidecar's.</summary>
public class NomadTaskResourceSettings
{
    /// <summary>CPU (MHz) reserved for the task, in place of the target's default.</summary>
    public int? Cpu { get; set; }

    /// <summary>Memory (MB) reserved for the task, in place of the target's default.</summary>
    public int? Memory { get; set; }

    /// <summary>
    /// Memory (MB) the task may use beyond <see cref="Memory"/> when the node has it to spare
    /// (Nomad's <c>memory_max</c>; the cluster must allow memory oversubscription). Unset by default.
    /// </summary>
    public int? MemoryMax { get; set; }

    /// <summary>
    /// The task's resources: these settings where they are set, otherwise the defaults. Throws a
    /// readable error, naming the setting (<paramref name="prefix"/> + <c>cpu</c>, or the default's
    /// name), for values Nomad would turn down.
    /// </summary>
    internal static NomadResources Resolve(
        NomadTaskResourceSettings? own, string prefix, int defaultCpu, string defaultCpuName, int defaultMemory, string defaultMemoryName)
    {
        var cpu = own?.Cpu ?? defaultCpu;
        var memory = own?.Memory ?? defaultMemory;
        if (cpu < 1)
        {
            throw new FormatException($"{(own?.Cpu is null ? defaultCpuName : prefix + "cpu")} must be at least 1 (MHz), not {cpu}.");
        }

        // Nomad's own minimum for a task's memory.
        if (memory < 10)
        {
            throw new FormatException($"{(own?.Memory is null ? defaultMemoryName : prefix + "memory")} must be at least 10 (MB), not {memory}.");
        }

        if (own?.MemoryMax is { } max && max < memory)
        {
            throw new FormatException($"{prefix}memoryMax ({max}) must be at least the task's memory ({memory}).");
        }

        return new NomadResources { Cpu = cpu, MemoryMB = memory, MemoryMaxMB = own?.MemoryMax };
    }
}

/// <summary>
/// One service's settings on Nomad, keyed by its Aspire resource name in the target's
/// <c>services</c> setting:
/// <c>"services": { "api": { "cpu": 500, "memory": 512, "memoryMax": 1024, "dapr": { "memory": 128 } } }</c>.
/// </summary>
public sealed class NomadServiceSettings : NomadTaskResourceSettings
{
    /// <summary>Default CPU (MHz) of a Dapr sidecar.</summary>
    public const int DefaultDaprCpu = 50;

    /// <summary>Default memory (MB) of a Dapr sidecar.</summary>
    public const int DefaultDaprMemory = 64;

    /// <summary>CPU (MHz) Nomad gives a Consul gateway's task by default.</summary>
    private const int DefaultGatewayCpu = 250;

    /// <summary>Memory (MB) Nomad gives a Consul gateway's task by default.</summary>
    private const int DefaultGatewayMemory = 128;

    /// <summary>
    /// CPU and memory of the service's Dapr sidecar, in place of the target's <c>defaultDaprCpu</c>
    /// and <c>defaultDaprMemory</c>.
    /// </summary>
    public NomadTaskResourceSettings? Dapr { get; set; }

    /// <summary>
    /// The resources of <paramref name="service"/>'s task: its own settings where it has them,
    /// otherwise the target's defaults. Throws a readable error for values Nomad would turn down.
    /// </summary>
    public static NomadResources Resources(
        string service, IReadOnlyDictionary<string, NomadServiceSettings>? services, int defaultCpu, int defaultMemory)
        => Resolve(services?.GetValueOrDefault(service), $"services.{service}.", defaultCpu, "defaultCpu", defaultMemory, "defaultMemory");

    /// <summary>
    /// The resources of <paramref name="service"/>'s Dapr sidecar: its <c>dapr</c> settings where it
    /// has them, otherwise the target's Dapr defaults (<see cref="DefaultDaprCpu"/> MHz and
    /// <see cref="DefaultDaprMemory"/> MB unless set).
    /// </summary>
    public static NomadResources DaprResources(
        string service, IReadOnlyDictionary<string, NomadServiceSettings>? services, int? defaultCpu, int? defaultMemory)
        => Resolve(services?.GetValueOrDefault(service)?.Dapr, $"services.{service}.dapr.",
            defaultCpu ?? DefaultDaprCpu, "defaultDaprCpu", defaultMemory ?? DefaultDaprMemory, "defaultDaprMemory");

    /// <summary>
    /// The resources of the Consul ingress gateway <paramref name="gateway"/>, or null when its
    /// settings have none, which leaves them to Nomad. A setting it doesn't have gets Nomad's default
    /// for a gateway: the target's <c>defaultCpu</c> and <c>defaultMemory</c> are for services.
    /// </summary>
    public static NomadResources? GatewayResources(string gateway, IReadOnlyDictionary<string, NomadServiceSettings>? services)
        => services?.GetValueOrDefault(gateway) is { } own && (own.Cpu ?? own.Memory ?? own.MemoryMax) is not null
            ? Resolve(own, $"services.{gateway}.", DefaultGatewayCpu, "Nomad's default CPU", DefaultGatewayMemory, "Nomad's default memory")
            : null;

    /// <summary>
    /// Warns, once per name in <paramref name="warned"/>, about settings for a service that isn't in
    /// the manifest, most likely a typo.
    /// </summary>
    public static void WarnUnknown(
        IReadOnlyDictionary<string, NomadServiceSettings>? services, IEnumerable<string> jobs, ISet<string> warned, ILogger logger)
    {
        if (services is null || services.Count == 0)
        {
            return;
        }

        var known = jobs.ToHashSet(StringComparer.Ordinal);
        foreach (var name in services.Keys.Where(n => !known.Contains(n) && warned.Add(n)).Order(StringComparer.Ordinal))
        {
            logger.LogWarning(
                "services.{Service} is ignored: there is no deployable resource named {Service} in the AppHost ({Known}).",
                name, name, string.Join(", ", known.Order(StringComparer.Ordinal)));
        }
    }
}
