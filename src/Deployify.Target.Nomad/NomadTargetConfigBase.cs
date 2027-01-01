using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Deployify.Target.Nomad;

/// <summary>
/// The settings the Nomad and Nomad + Consul targets share, stored under the same keys in
/// targetConfig["nomad"] and targetConfig["nomadconsul"]. A setting that applies to both goes here,
/// so neither target can miss it. What differs stays in the target's own class: how to reach the
/// cluster (Nomad + Consul groups that in blocks) and its networking.
/// </summary>
public abstract class NomadTargetConfigBase
{
    // ── What the shared code reads, wherever the target keeps it ──────────────

    /// <summary>The Nomad address requests go to: the setting, NOMAD_ADDR or localhost. Not stored.</summary>
    [JsonIgnore]
    public abstract string NomadApiAddress { get; }

    /// <summary>The Nomad namespace of the jobs. Not stored under this name.</summary>
    [JsonIgnore]
    public abstract string JobNamespace { get; }

    /// <summary>The folder of deployify-state.json, which relative paths in the settings are in. Not stored.</summary>
    [JsonIgnore]
    public string? StateDirectory { get; set; }

    // ── Jobs ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Put before the name of every job, with a '-' between (<c>pr-42</c> makes <c>pr-42-api</c>), and so
    /// of its services, variables and host volumes, to keep environments that share a Nomad namespace or
    /// a Consul catalog apart (see <see cref="NomadJobNames"/>). <c>env add --extends</c> sets it to the
    /// new environment's name. Null (the default) names each job after its service.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobPrefix { get; set; }

    /// <summary>Nomad datacenters the jobs run in.</summary>
    public List<string> Datacenters { get; set; } = ["dc1"];

    /// <summary>
    /// Emits <c>auto_revert = true</c> in every job's update block, so Nomad goes back to the
    /// last stable job version by itself when a deployment fails. Deployify's health-gated rollout
    /// notices that and doesn't revert a second time. Defaults to true.
    /// </summary>
    public bool AutoRevert { get; set; } = true;

    /// <summary>
    /// The timings of every job's update block: <c>minHealthyTime</c> (default 30s),
    /// <c>healthyDeadline</c> (10m) and <c>progressDeadline</c> (15m, 0 for none), as Go durations.
    /// Unset means the defaults, so the state file only holds the timings you change.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NomadUpdateSettings? Update { get; set; }

    /// <summary>
    /// Base port for automatic port assignment when Aspire bindings have no containerPort.
    /// Each service binding gets an incrementing port starting from this value.
    /// Defaults to 8080.
    /// </summary>
    public int BasePort { get; set; } = 8080;

    // ── Resources and volumes ─────────────────────────────────────────────────

    /// <summary>CPU (MHz) reserved for each task. Defaults to 256.</summary>
    public int DefaultCpu { get; set; } = 256;

    /// <summary>Memory (MB) reserved for each task. Defaults to 256.</summary>
    public int DefaultMemory { get; set; } = 256;

    /// <summary>
    /// Per-service settings, keyed by Aspire resource name: <c>cpu</c>, <c>memory</c>, <c>memoryMax</c>
    /// and <c>dapr</c> (the same three for its Dapr sidecar)
    /// (see <see cref="NomadServiceSettings"/>). Unset by default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, NomadServiceSettings>? Services { get; set; }

    /// <summary>CPU (MHz) reserved for each Dapr sidecar. Unset means 50.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DefaultDaprCpu { get; set; }

    /// <summary>Memory (MB) reserved for each Dapr sidecar. Unset means 64.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DefaultDaprMemory { get; set; }

    /// <summary>
    /// When true (the default), <c>apply</c> creates each host volume a service mounts that Nomad
    /// doesn't have yet (a dynamic host volume, Nomad 1.10 or later), on a node in the datacenters.
    /// Set to false when the host volumes are in the Nomad clients' configuration instead.
    /// </summary>
    public bool CreateVolumes { get; set; } = true;

    // ── Registry auth ─────────────────────────────────────────────────────────

    /// <summary>
    /// Docker registry username. When set together with <see cref="RegistryPassword"/>,
    /// an <c>auth { username = ... password = ... }</c> block is emitted inside the Docker
    /// task config of every image on that registry (see <see cref="RegistryServer"/>), so Nomad
    /// agents can pull from it without requiring a prior <c>docker login</c> on the host.
    /// </summary>
    public string? RegistryUsername { get; set; }

    /// <summary>
    /// Docker registry password or access token. Prefer <c>"env:VAR_NAME"</c> so the secret
    /// stays out of deployify-state.json; when unset, DEPLOYIFY_REGISTRY_PASSWORD is used.
    /// </summary>
    public string? RegistryPassword { get; set; }

    /// <summary>
    /// The registry <see cref="RegistryUsername"/> and <see cref="RegistryPassword"/> are for, such as
    /// "https://myregistry.azurecr.io". When unset, they are for the registry in containerRegistry, or
    /// Docker Hub without one. Only images on that registry get the auth block.
    /// </summary>
    public string? RegistryServer { get; set; }

    /// <summary>
    /// How tasks get <see cref="RegistryPassword"/>: <c>Secret</c> (the default) keeps it in a Nomad
    /// Variable that the task reads when it pulls (Nomad 1.11 or later); <c>JobSpec</c> writes it into
    /// the job, where anyone who can read the job sees it; <c>Client</c> leaves registry auth to the
    /// Nomad clients' Docker or Podman plugin configuration.
    /// </summary>
    public RegistryAuthMode RegistryAuth { get; set; } = RegistryAuthMode.Secret;

    // ── Service registration and health checks ────────────────────────────────

    /// <summary>
    /// When true (the default), each service with bindings is registered with a health check. When
    /// false, the Nomad target registers nothing; Nomad + Consul leaves out only the check, because
    /// Consul Connect needs the registration.
    /// </summary>
    public bool RegisterServices { get; set; } = true;

    /// <summary>
    /// Health check type: "tcp" (default) checks the service's port is open, "http" calls
    /// <see cref="HealthCheckPath"/>, "none" registers the service without a check, also one of the AppHost.
    /// TCP is the default because Aspire's ServiceDefaults only map /health in the
    /// Development environment, so an HTTP check fails in a Production container.
    /// With "http", non-HTTP services (Redis, Postgres, …) get a TCP check.
    /// Any other value is an error.
    /// </summary>
    public string HealthCheckType { get; set; } = "tcp";

    /// <summary>HTTP path used when <see cref="HealthCheckType"/> is "http". Defaults to "/health".</summary>
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Health check interval. Defaults to "10s".</summary>
    public string HealthCheckInterval { get; set; } = "10s";

    /// <summary>Health check timeout. Defaults to "2s".</summary>
    public string HealthCheckTimeout { get; set; } = "2s";

    /// <summary>
    /// How long after a task starts (its image pull included) failed health checks don't restart it, as a Go
    /// duration. Unset by default, which means the update block's <c>healthyDeadline</c> (10m).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HealthCheckGrace { get; set; }
}
