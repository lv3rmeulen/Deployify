using System.Collections.Generic;
using System.Text.Json.Nodes;
using Deployify.Yaml;
using YamlDotNet.Serialization;

namespace Deployify.Target.Compose;

// The parts of the Compose file format (https://docs.docker.com/reference/compose-file/) that
// Deployify writes. Property names become snake_case keys; null properties are left out. Values
// that come from the user or the app are Quoted.

internal sealed class ComposeFileServices
{
    public required Dictionary<string, ComposeServiceDefinition> Services { get; init; }
}

internal sealed class ComposeFileVolumes
{
    /// <summary>A volume with no settings is null (<c>data:</c>), which Compose reads as the defaults.</summary>
    public required Dictionary<string, ComposeVolumeDefinition?> Volumes { get; init; }
}

internal sealed class ComposeFileConfigs
{
    public required Dictionary<string, ComposeConfigDefinition> Configs { get; init; }
}

internal sealed class ComposeFileNetworks
{
    public required Dictionary<string, ComposeNetworkDefinition> Networks { get; init; }
}

internal sealed class ComposeServiceDefinition
{
    /// <summary>The service's own settings, which <see cref="ComposeSettingsOverlay"/> lays over the fields below.</summary>
    [YamlIgnore]
    public IReadOnlyList<JsonObject> Settings { get; init; } = [];

    /// <summary>True for a run-once job's own compose file.</summary>
    [YamlIgnore]
    public bool IsJob { get; init; }

    public required Quoted Image { get; init; }
    public List<string>? Entrypoint { get; init; }
    public List<string>? Command { get; init; }
    public required string Restart { get; init; }
    public List<string>? Profiles { get; init; }
    public List<Quoted>? Ports { get; init; }
    public List<string>? EnvFile { get; init; }
    public Dictionary<string, Quoted>? Environment { get; init; }
    /// <summary>Short-syntax strings from the target config, and <see cref="ComposeMountDefinition"/>s from the AppHost.</summary>
    public List<object>? Volumes { get; init; }
    public List<ComposeServiceConfig>? Configs { get; init; }
    /// <summary>Only <c>replicas</c>, and only when a service runs other than one container.</summary>
    public ComposeDeploy? Deploy { get; init; }

    public ComposeHealthcheck? Healthcheck { get; init; }
    public string? NetworkMode { get; init; }
    public List<string>? Networks { get; init; }

    /// <summary>
    /// The short form (a list of service names) or the long form (service name →
    /// <see cref="ComposeDependency"/>).
    /// </summary>
    public object? DependsOn { get; init; }
}

internal sealed class ComposeMountDefinition
{
    public required string Type { get; init; }
    public required string Source { get; init; }
    public required string Target { get; init; }
    public bool? ReadOnly { get; init; }
}

/// <summary>A config in a service: where the container sees it.</summary>
internal sealed class ComposeServiceConfig
{
    public required string Source { get; init; }
    public required string Target { get; init; }
    public required Quoted Uid { get; init; }
    public required Quoted Gid { get; init; }
    public required Quoted Mode { get; init; }
}

internal sealed class ComposeConfigDefinition
{
    public required Quoted Content { get; init; }
}

internal sealed class ComposeDeploy
{
    public required int Replicas { get; init; }
}

internal sealed class ComposeHealthcheck
{
    public required List<Quoted> Test { get; init; }
    public string? Interval { get; init; }
    public string? Timeout { get; init; }
    public int? Retries { get; init; }
    public string? StartPeriod { get; init; }
}

internal sealed class ComposeDependency
{
    public required string Condition { get; init; }
}

internal sealed class ComposeVolumeDefinition
{
    public required string Driver { get; init; }
}

internal sealed class ComposeNetworkDefinition
{
    public bool? External { get; init; }
    public string? Driver { get; init; }
}
