using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.SecretBackends;
using Deployify.Core.State;

namespace Deployify.Core.Models;

/// <summary>
/// Root state file (deployify-state.json).
/// Holds multiple named environments and tracks which one is active.
/// </summary>
public sealed class DeployifyStateFile
{
    /// <summary>
    /// Format version of this file; see <see cref="StateFormat.StateFile"/>. Files from before
    /// versioning have none and read as version 0. Always written as the current version.
    /// </summary>
    [JsonPropertyOrder(-1)]
    public int FormatVersion { get; set; } = StateFormat.StateFile;

    /// <summary>Name of the currently active environment.</summary>
    public string ActiveEnvironment { get; set; } = "local";

    /// <summary>All configured environments, keyed by name.</summary>
    public Dictionary<string, EnvironmentConfig> Environments { get; set; } = [];
}

/// <summary>
/// Per-environment configuration.
/// <see cref="Target"/> determines which deployment platform is used;
/// target-specific settings live in <see cref="TargetConfig"/>.
/// </summary>
public sealed class EnvironmentConfig
{
    /// <summary>
    /// The environment's name (its key in <see cref="DeployifyStateFile.Environments"/>). Not
    /// persisted: set when the environment is loaded, so targets can tag what they create with it.
    /// </summary>
    [JsonIgnore]
    public string? Name { get; set; }

    /// <summary>
    /// The folder of the deployify-state.json this environment was read from, for paths in it that
    /// are relative to that file (a Dapr components folder). Null when it wasn't read from a file.
    /// </summary>
    [JsonIgnore]
    public string? StateDirectory { get; set; }

    /// <summary>
    /// Name of the environment this one builds on. It starts from that environment's settings
    /// and the state file holds only what differs: objects merge key by key, anything else
    /// (lists included) replaces the base's value, and <c>null</c> removes it. Chains are allowed
    /// (prod extends staging extends base). See <see cref="EnvironmentInheritance"/>.
    /// </summary>
    [JsonPropertyOrder(-1)]
    public string? Extends { get; set; }

    /// <summary>
    /// When true, this environment only holds settings for others to extend: commands refuse to
    /// deploy it or make it active. Not inherited.
    /// </summary>
    [JsonPropertyOrder(-1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Abstract { get; set; }

    /// <summary>How this environment was read from the file, when it extends another; see <see cref="EnvironmentInheritance"/>.</summary>
    [JsonIgnore]
    internal EnvironmentLayer? Loaded { get; set; }

    /// <summary>
    /// The deployment platform for this environment.
    /// Drives which <see cref="IDeploymentTarget"/> is resolved at runtime.
    /// </summary>
    public DeploymentTargetType Target { get; set; } = DeploymentTargetType.Nomad;

    /// <summary>Container registry base URL, e.g. registry.example.com/myapp</summary>
    public string? ContainerRegistry { get; set; }

    /// <summary>Default image tag applied to every service</summary>
    public string ImageTag { get; set; } = "latest";

    /// <summary>
    /// Digests of the images Deployify published, loaded from deployment state when a command
    /// starts and added to by publish. Not part of the state file.
    /// </summary>
    [JsonIgnore]
    public PublishedImages PublishedImages { get; set; } = new();

    /// <summary>Folder where generated output files are written (relative to AppHost dir)</summary>
    public string OutputPath { get; set; } = "deployify-output";

    /// <summary>Per-service overrides keyed by service name</summary>
    public Dictionary<string, ServiceOverride> ServiceOverrides { get; set; } = [];

    /// <summary>
    /// Manifest resources Deployify can't deploy (executables, Azure or AWS infrastructure,
    /// unknown types) that you know about and handle another way. Deployify
    /// reports every such resource; listing one here turns the warning, or the error that stops a
    /// deploy when a service depends on it, into an info line.
    /// </summary>
    public List<string> IgnoreResources { get; set; } = [];

    /// <summary>
    /// Values for Aspire <c>parameter.v0</c> resources, keyed by parameter name, or
    /// <c>name.input</c> for an input other than <c>value</c>. A value of <c>"env:NAME"</c> is read
    /// from environment variable NAME, which is how secret parameters should be supplied.
    /// Parameters not listed here fall back to a <c>Parameters__name</c> environment variable,
    /// then the manifest's default, then a generated value kept in deployify-parameters.json.
    /// </summary>
    public Dictionary<string, string> Parameters { get; set; } = [];

    /// <summary>
    /// Where parameter values come from at run time. Not persisted: the CLI sets it to a source
    /// backed by deployify-parameters.json, and <see cref="ParameterResolution.For"/> falls back
    /// to an in-memory source so every generator in one run sees the same values.
    /// </summary>
    [JsonIgnore]
    public IParameterSource? ParameterSource { get; set; }

    /// <summary>
    /// Container runtime used when publishing images via <c>dotnet publish -t:PublishContainer</c>.
    /// Defaults to <see cref="ContainerRuntime.Docker"/>.
    /// Set to <see cref="ContainerRuntime.Podman"/> to use rootless Podman instead.
    /// </summary>
    public ContainerRuntime ContainerRuntime { get; set; } = ContainerRuntime.Docker;

    /// <summary>
    /// When true, a deployment artifact for the Aspire Dashboard container is generated
    /// alongside the application services. Defaults to false.
    /// </summary>
    public bool DeployDashboard { get; set; } = false;

    /// <summary>
    /// Settings for the injected Aspire Dashboard container.
    /// Only used when <see cref="DeployDashboard"/> is true.
    /// </summary>
    public DashboardConfig Dashboard { get; set; } = new();

    /// <summary>
    /// Absolute path to the Aspire AppHost project directory.
    /// Used to resolve relative resource paths in the manifest (e.g. ../../External/...).
    /// Set automatically by <c>deployify init --project-path</c>.
    /// </summary>
    public string? AppHostPath { get; set; }

    /// <summary>
    /// Target OS for container images, passed as <c>--os</c> to dotnet publish.
    /// Defaults to "linux". Change to "windows" for Windows containers.
    /// </summary>
    public string ContainerOs { get; set; } = "linux";

    /// <summary>
    /// Target CPU architecture for container images, passed as <c>--arch</c> to dotnet publish.
    /// Defaults to "x64". Set to "arm64" when deploying to ARM64 hosts (e.g. Raspberry Pi, Apple Silicon).
    /// Common values: x64, arm64, arm.
    /// </summary>
    public string ContainerArch { get; set; } = "x64";

    /// Services that already have dapr annotations in the manifest are always handled;
    /// this flag additionally enables Dapr for services that don't have explicit annotations.
    /// </summary>
    public bool DeployDapr { get; set; } = false;

    /// <summary>
    /// Dapr sidecar configuration. Only used when <see cref="DeployDapr"/> is true
    /// or when dapr annotations are present on a resource.
    /// </summary>
    public DaprConfig Dapr { get; set; } = new();

    /// <summary>
    /// Where secret values are kept. With an external backend (Kubernetes Secrets, SSM, Vault)
    /// generated artifacts and this file only hold references; see <see cref="SecretsConfig"/>.
    /// </summary>
    public SecretsConfig Secrets { get; set; } = new();

    /// <summary>
    /// Target-specific configuration bag.
    /// Keyed by target name (e.g. "nomad", "kubernetes", "compose"), ignoring case like every
    /// other key in the state file, so "Nomad" finds the "nomad" section.
    /// Deserialized into the appropriate config type by the target itself.
    /// </summary>
    public Dictionary<string, object?> TargetConfig
    {
        get => _targetConfig;
        set => _targetConfig = value.Comparer == StringComparer.OrdinalIgnoreCase
            ? value
            : new Dictionary<string, object?>(value, StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, object?> _targetConfig = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A copy of this environment with one target-config entry replaced, for a target that hands
    /// an adjusted config to another target (OVHcloud passes the Kubernetes target the kubeconfig
    /// it fetched). Everything else, <see cref="Secrets"/> included, is shared with this instance,
    /// so what the other target records there (secret references) is not lost.
    /// </summary>
    public EnvironmentConfig WithTargetConfig(string key, object? value)
    {
        var copy = (EnvironmentConfig)MemberwiseClone();
        copy.TargetConfig = new Dictionary<string, object?>(TargetConfig) { [key] = value };
        return copy;
    }

    /// <summary>
    /// Where deployment state (inventory, generated parameters, rollout journals and the lock)
    /// is kept. Null keeps it in local files next to this one; set a remote backend so CI runners
    /// and colleagues share it.
    /// </summary>
    public StateBackendConfig? State { get; set; }

    /// <summary>
    /// How services are rolled out: Rolling (the platform's own update, the default), Canary or
    /// BlueGreen. Null means Rolling. A service's <see cref="ServiceOverride.Rollout"/> replaces it
    /// for that service. See <see cref="RolloutStrategies"/>.
    /// </summary>
    public RolloutConfig? Rollout { get; set; }

    /// <summary>When true, <c>deployify destroy</c> refuses to run against this environment.</summary>
    public bool Protected { get; set; }

    /// <summary>
    /// How long the environment lives after its last deploy, such as <c>72h</c> or <c>7d</c>
    /// (<c>m</c>, <c>h</c>, <c>d</c> and <c>w</c>). Each deploy records when it ran, and
    /// <c>deployify env expire</c> destroys the environments whose time is up. Environments that
    /// extend this one inherit it, which is how PR environments get one, but an environment the
    /// state file lists only expires by a Ttl it sets itself; <c>never</c> turns an inherited one
    /// off. Null: the environment never expires. See <see cref="EnvironmentExpiry"/>.
    /// </summary>
    public string? Ttl { get; set; }

    /// <summary>
    /// When true, apply, ci and <c>aspire deploy</c> remove services that are no longer in the manifest
    /// (as <c>apply --prune</c>).
    /// Only services Deployify deployed and still marks as its own are ever removed.
    /// </summary>
    public bool Prune { get; set; }

    /// <summary>
    /// SBOMs for the images publish builds, attached to the pushed images as attestations.
    /// Off unless <see cref="SbomConfig.Enabled"/> is set.
    /// </summary>
    public SbomConfig Sbom { get; set; } = new();

    /// <summary>
    /// Signing the images publish pushes with cosign, and which signatures
    /// <c>--require-signature</c> trusts. Off unless <see cref="SigningConfig.Enabled"/> is set.
    /// </summary>
    public SigningConfig Signing { get; set; } = new();

    /// <summary>
    /// Drift checks (<c>deployify drift</c>): whether this environment is checked and where alerts
    /// go. Null checks it without sending alerts. See <see cref="DriftConfig"/>.
    /// </summary>
    public DriftConfig? Drift { get; set; }
}

/// <summary>
/// Configuration for the optional Aspire Dashboard container deployment.
/// </summary>
public sealed class DashboardConfig
{
    /// <summary>
    /// Image tag for mcr.microsoft.com/dotnet/aspire-dashboard.
    /// Defaults to "latest". Pin to a specific version in production.
    /// </summary>
    public string ImageTag { get; set; } = "latest";

    /// <summary>Host port the dashboard UI is exposed on. Defaults to 18888.</summary>
    public int Port { get; set; } = 18888;

    /// <summary>Host port for the OTLP gRPC endpoint. Defaults to 18889.</summary>
    public int OtlpPort { get; set; } = 18889;

    /// <summary>
    /// When set, the dashboard login requires this token.
    /// Maps to DASHBOARD__FRONTEND__AUTHMODE=BrowserToken and
    /// DASHBOARD__FRONTEND__BROWSERTOKEN env vars.
    /// When null, the dashboard makes up a token each time it starts and writes it to its log.
    /// </summary>
    public string? BrowserToken { get; set; }

    /// <summary>CPU reservation passed to the target (e.g. "100m" for Kubernetes, 100 for Nomad MHz).</summary>
    public string Cpu { get; set; } = "100m";

    /// <summary>Memory reservation passed to the target (e.g. "128Mi" for Kubernetes, 128 for Nomad MB).</summary>
    public string Memory { get; set; } = "128Mi";
}

/// <summary>
/// Configuration for Dapr sidecar injection.
/// </summary>
public sealed class DaprConfig
{
    /// <summary>
    /// Dapr sidecar image tag. Defaults to "latest".
    /// Used for Nomad (explicit sidecar task) and Compose (daprd container).
    /// Kubernetes and ACA use the platform-managed sidecar injector.
    /// </summary>
    public string DaprVersion { get; set; } = "latest";

    /// <summary>
    /// Base port for Dapr HTTP API on each service (e.g. 3500).
    /// For Nomad/Compose where ports must not collide, each service gets
    /// DaprHttpPort + index.
    /// </summary>
    public int DaprHttpPort { get; set; } = 3500;

    /// <summary>Base port for Dapr gRPC API (e.g. 50001).</summary>
    public int DaprGrpcPort { get; set; } = 50001;

    /// <summary>
    /// Path to Dapr components directory. Mounted into the sidecar container at runtime (Nomad, Compose);
    /// on Azure Container Apps, its components are created in the Container Apps environment.
    /// </summary>
    public string? ComponentsPath { get; set; }

    /// <summary>
    /// Path to Dapr configuration file (for Nomad and Compose).
    /// </summary>
    public string? ConfigPath { get; set; }

    /// <summary>
    /// Log level for the Dapr sidecar. Defaults to "info".
    /// </summary>
    public string LogLevel { get; set; } = "info";
}

/// <summary>
/// Constants for Dapr sidecar injection.
/// </summary>
public static class DaprConstants
{
    public const string SidecarImage = "daprio/daprd";
    public const string AppIdAnnotation = "dapr/app-id";
    public const string AppPortAnnotation = "dapr/app-port";
    public const string AppProtocolAnnotation = "dapr/app-protocol";
    public const string EnabledAnnotation = "dapr/enabled";
    public const string HttpPortAnnotation = "dapr/http-port";
    public const string GrpcPortAnnotation = "dapr/grpc-port";
}

/// <summary>
/// Constants for the injected Aspire Dashboard resource.
/// Targets use these to recognize and handle the dashboard specially if needed.
/// </summary>
public static class AspireDashboard
{
    public const string ResourceName = "aspire-dashboard";
    public const string Image = "mcr.microsoft.com/dotnet/aspire-dashboard";
    public const string ResourceType = "container.v0";

    /// <summary>The name of the binding that takes telemetry (OTLP over gRPC).</summary>
    public const string OtlpBinding = "otlp";
}

public sealed class ServiceOverride
{
    public string? ImageTag { get; set; }
    public int? Count { get; set; }
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>This service's rollout strategy, replacing the environment's <c>rollout</c> section as a whole.</summary>
    public RolloutConfig? Rollout { get; set; }

    /// <summary>
    /// True runs this resource once, to completion, on every apply instead of deploying it as a
    /// service (a database migration): after the services it uses and before the others. False
    /// deploys it as a service even though the AppHost waits for it with <c>WaitForCompletion</c>.
    /// Null (the default) follows the AppHost.
    /// </summary>
    public bool? RunOnce { get; set; }

    /// <summary>
    /// Runs this resource as a scheduled job instead of a service: a cron expression of five fields, in UTC, such as
    /// <c>0 3 * * *</c>. It wins over the AppHost's <c>WithDeployifySchedule</c>. Null (the default) follows the AppHost.
    /// </summary>
    public string? Schedule { get; set; }

    /// <summary>
    /// How long one run of a job may take. A run-once job then stops the apply (default 600 seconds); a scheduled
    /// job's run is stopped by the platform (default 1800).
    /// </summary>
    public int? JobTimeoutSeconds { get; set; }

    /// <summary>
    /// Artifact download URL written by <c>deployify package</c>.
    /// Used by the Nomad raw_exec job generator to emit the <c>artifact { source }</c> block.
    /// </summary>
    public string? ArtifactUrl { get; set; }

    /// <summary>
    /// Checksum of the artifact at <see cref="ArtifactUrl"/> (<c>sha256:&lt;hex&gt;</c>), written by
    /// <c>deployify package</c>. Nomad refuses a download that doesn't match it.
    /// </summary>
    public string? ArtifactChecksum { get; set; }
}

public enum DeploymentMode
{
    Docker,
    RawExec
}

public enum ContainerRuntime
{
    /// <summary>Use Docker (default). Passes no extra flags to dotnet publish.</summary>
    Docker,

    /// <summary>
    /// Use Podman. Passes <c>-p:LocalRegistry=podman</c> to dotnet publish,
    /// builds Dockerfiles with <c>podman build</c>, and deploys with <c>podman compose</c> on the Compose target.
    /// Requires .NET 8+ SDK and Podman 4+ on PATH; Compose needs Podman 5.4+ and Docker Compose.
    /// </summary>
    Podman
}

/// <summary>
/// Shared JSON options for deserializing target config bags.
/// Must include <see cref="System.Text.Json.Serialization.JsonStringEnumConverter"/>
/// so that enum values stored as strings (e.g. "Docker", "Fargate") round-trip correctly.
/// </summary>
public static class TargetConfigJsonOptions
{
    public static readonly System.Text.Json.JsonSerializerOptions Default = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
