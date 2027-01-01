using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Deployify.Target.Nomad.Api;

// The subset of Nomad's job API (https://developer.hashicorp.com/nomad/api-docs/json-jobs) that
// Deployify writes. Property names match the API; null properties are left out of the JSON.
// Durations are nanoseconds (see NomadDuration). Driver config keeps the driver's own
// snake_case keys, the same as in an HCL config block.

public sealed class NomadApiJob
{
    [JsonPropertyName("ID")] public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public string Type => "service";
    public required List<string> Datacenters { get; init; }
    public required Dictionary<string, string> Meta { get; init; }
    public required List<NomadTaskGroup> TaskGroups { get; init; }
}

public sealed class NomadTaskGroup
{
    public required string Name { get; init; }
    public required int Count { get; init; }
    public NomadUpdateStrategy? Update { get; init; }
    public List<NomadNetwork>? Networks { get; init; }

    /// <summary>Host volumes the group's tasks mount, by the name their <c>volume_mount</c> uses.</summary>
    public Dictionary<string, NomadVolumeRequest>? Volumes { get; init; }

    public List<NomadService>? Services { get; init; }
    /// <summary>Null for an ingress gateway group, whose only task is the one Nomad injects.</summary>
    public List<NomadTask>? Tasks { get; init; }
}

public sealed class NomadUpdateStrategy
{
    public required long MinHealthyTime { get; init; }
    public required long HealthyDeadline { get; init; }
    public required long ProgressDeadline { get; init; }
    public required bool AutoRevert { get; init; }

    /// <summary>Allocations of a new version started next to the old ones; set for canary and blue-green.</summary>
    public int? Canary { get; init; }

    /// <summary>Promote canaries without being asked. Always false when <see cref="Canary"/> is set: Deployify promotes.</summary>
    public bool? AutoPromote { get; init; }
}

public sealed class NomadNetwork
{
    public required string Mode { get; init; }
    public List<NomadNetworkPort>? ReservedPorts { get; init; }
    public List<NomadNetworkPort>? DynamicPorts { get; init; }
}

/// <summary>A static (reserved) port has a Value; a dynamic one only maps To a container port.</summary>
public sealed class NomadNetworkPort
{
    public required string Label { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Value { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int To { get; init; }

    /// <summary>The client host network the port binds on (its <c>host_network</c>); null for the default.</summary>
    public string? HostNetwork { get; init; }
}

public sealed class NomadService
{
    public required string Name { get; init; }
    public string? PortLabel { get; init; }
    public string? Provider { get; init; }
    public List<string>? Tags { get; init; }
    public List<NomadServiceCheck>? Checks { get; init; }
    public NomadConsulConnect? Connect { get; init; }

    /// <summary>Tags of the service while its allocation is an unpromoted canary, so routers can leave it out.</summary>
    public List<string>? CanaryTags { get; init; }
}

public sealed class NomadServiceCheck
{
    public string? Name { get; init; }
    public required string Type { get; init; }
    public string? Path { get; init; }

    /// <summary>"https" when the container itself speaks it; null for http.</summary>
    public string? Protocol { get; init; }
    public bool? TLSSkipVerify { get; init; }
    public string? PortLabel { get; init; }

    /// <summary>"alloc" checks the allocation's own address (bridge networking) rather than a host port.</summary>
    public string? AddressMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Expose { get; init; }
    public required long Interval { get; init; }
    public required long Timeout { get; init; }

    /// <summary>Consul only: Nomad turns down a job that sets either with its own service provider.</summary>
    public int? SuccessBeforePassing { get; init; }
    public int? FailuresBeforeCritical { get; init; }
    public NomadCheckRestart? CheckRestart { get; init; }
}

public sealed class NomadCheckRestart
{
    public required int Limit { get; init; }
    public required long Grace { get; init; }
}

public sealed class NomadTask
{
    public required string Name { get; init; }
    public required string Driver { get; init; }
    public List<NomadTaskArtifact>? Artifacts { get; init; }
    public required Dictionary<string, object> Config { get; init; }
    public Dictionary<string, string>? Env { get; init; }
    public List<NomadTemplate>? Templates { get; init; }
    public List<NomadVolumeMount>? VolumeMounts { get; init; }

    /// <summary>Secrets the task reads when it starts (Nomad 1.11 or later), for use as <c>${secret.name.key}</c>.</summary>
    public List<NomadSecret>? Secrets { get; init; }
    public required NomadResources Resources { get; init; }
    public NomadTaskLifecycle? Lifecycle { get; init; }
}

/// <summary>A task <c>secret</c> block: <see cref="Path"/> in the <see cref="Provider"/> store, read when the task starts.</summary>
public sealed class NomadSecret
{
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string Path { get; init; }
}

public sealed class NomadTaskArtifact
{
    public required string GetterSource { get; init; }
    public Dictionary<string, string>? GetterOptions { get; init; }
    public string? RelativeDest { get; init; }
}

public sealed class NomadTemplate
{
    public required string EmbeddedTmpl { get; init; }
    public required string DestPath { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Envvars { get; init; }
    public string? ChangeMode { get; init; }

    /// <summary>Template delimiters other than <c>{{</c> and <c>}}</c>, for a file to copy as it is.</summary>
    public string? LeftDelim { get; init; }
    public string? RightDelim { get; init; }
}

public sealed class NomadResources
{
    [JsonPropertyName("CPU")] public required int Cpu { get; init; }
    public required int MemoryMB { get; init; }

    /// <summary>Memory the task may use beyond <see cref="MemoryMB"/> when the node has it to spare. Null leaves it out.</summary>
    public int? MemoryMaxMB { get; init; }
}

public sealed class NomadTaskLifecycle
{
    public required string Hook { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Sidecar { get; init; }
}

// ── Consul Connect ────────────────────────────────────────────────────────────

public sealed class NomadConsulConnect
{
    public NomadSidecarService? SidecarService { get; init; }
    public NomadConsulGateway? Gateway { get; init; }
    public NomadConnectSidecarTask? SidecarTask { get; init; }
}

/// <summary>
/// Overrides for the proxy task Nomad adds for a gateway. Once a job has this block, Nomad fills in
/// what it leaves out with the defaults of an ordinary task, not with those of a gateway.
/// </summary>
public sealed class NomadConnectSidecarTask
{
    public required NomadResources Resources { get; init; }
    public required NomadLogConfig LogConfig { get; init; }

    /// <summary>In nanoseconds.</summary>
    public required long ShutdownDelay { get; init; }
}

public sealed class NomadLogConfig
{
    public required int MaxFiles { get; init; }
    public required int MaxFileSizeMB { get; init; }
}

public sealed class NomadSidecarService
{
    public NomadConsulProxy? Proxy { get; init; }
}

public sealed class NomadConsulProxy
{
    public List<NomadConsulUpstream>? Upstreams { get; init; }
}

public sealed class NomadConsulUpstream
{
    public required string DestinationName { get; init; }
    public required int LocalBindPort { get; init; }
}

public sealed class NomadConsulGateway
{
    public required NomadConsulGatewayProxy Proxy { get; init; }
    public required NomadConsulIngressConfig Ingress { get; init; }
}

/// <summary>Gateway proxy settings; Deployify uses Consul's defaults, so this is empty.</summary>
public sealed class NomadConsulGatewayProxy;

public sealed class NomadConsulIngressConfig
{
    public required List<NomadConsulIngressListener> Listeners { get; init; }
}

public sealed class NomadConsulIngressListener
{
    public required int Port { get; init; }
    public required string Protocol { get; init; }
    public required List<NomadConsulIngressService> Services { get; init; }
}

public sealed class NomadConsulIngressService
{
    public required string Name { get; init; }
}

// ── Volumes ───────────────────────────────────────────────────────────────────

/// <summary>A group's <c>volume</c> block: a host volume, by the name Nomad knows it under.</summary>
public sealed class NomadVolumeRequest
{
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Source { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ReadOnly { get; init; }
}

/// <summary>A task's <c>volume_mount</c> block.</summary>
public sealed class NomadVolumeMount
{
    public required string Volume { get; init; }
    public required string Destination { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ReadOnly { get; init; }
}

/// <summary>A placement constraint, here for where a new host volume goes.</summary>
public sealed class NomadConstraint
{
    public required string LTarget { get; init; }
    public required string RTarget { get; init; }
    public required string Operand { get; init; }
}
