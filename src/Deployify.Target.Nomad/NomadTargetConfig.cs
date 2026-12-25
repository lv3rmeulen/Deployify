using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Deployify.Target.Nomad;

/// <summary>
/// Nomad-specific settings stored under targetConfig["nomad"] in deployify-state.json.
/// </summary>
public sealed class NomadTargetConfig : INomadTargetSettings
{
    /// <summary>Nomad API address. When unset, NOMAD_ADDR is used, else http://localhost:4646.</summary>
    public string? Address { get; set; }

    /// <summary>
    /// Nomad region to send requests and register jobs in (a multi-region federation). When unset,
    /// NOMAD_REGION is used, else the region of the server at <see cref="Address"/>.
    /// </summary>
    public string? Region { get; set; }

    // TLS, as the nomad CLI's -ca-cert, -ca-path, -client-cert, -client-key, -tls-server-name and
    // -tls-skip-verify; each, when unset, from NOMAD_CACERT, NOMAD_CAPATH, NOMAD_CLIENT_CERT,
    // NOMAD_CLIENT_KEY, NOMAD_TLS_SERVER_NAME and NOMAD_SKIP_VERIFY. Paths are relative to the folder
    // of deployify-state.json.

    /// <summary>PEM file of the CA that signed the Nomad servers' certificates.</summary>
    public string? CaCert { get; set; }

    /// <summary>Folder of PEM CA files, as an alternative to <see cref="CaCert"/>.</summary>
    public string? CaPath { get; set; }

    /// <summary>PEM client certificate, for a cluster with <c>verify_https_client</c> (mTLS).</summary>
    public string? ClientCert { get; set; }

    /// <summary>PEM key of <see cref="ClientCert"/>; may be left out when the certificate file holds it.</summary>
    public string? ClientKey { get; set; }

    /// <summary>Name to expect on the server's certificate, such as <c>server.global.nomad</c>.</summary>
    public string? TlsServerName { get; set; }

    /// <summary>Don't verify the server's certificate. For testing only.</summary>
    public bool? TlsSkipVerify { get; set; }

    /// <summary>The folder of deployify-state.json, which relative paths above are in. Not stored.</summary>
    [JsonIgnore]
    public string? StateDirectory { get; set; }

    /// <summary>The address requests go to: <see cref="Address"/>, NOMAD_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveAddress => ApiConnection.NomadAddress(Address);

    string INomadTargetSettings.NomadApiAddress => EffectiveAddress;
    string INomadTargetSettings.JobNamespace => Namespace;

    /// <summary>
    /// Nomad ACL token. Prefer <c>"env:VAR_NAME"</c>; when unset, NOMAD_TOKEN is used.
    /// </summary>
    public string? Token { get; set; }

    public string Namespace { get; set; } = "default";

    /// <summary>
    /// Put before the name of every job, with a '-' between (<c>pr-42</c> makes <c>pr-42-api</c>), and so
    /// of its services, variables and host volumes, to keep environments that share a namespace apart
    /// (see <see cref="NomadJobNames"/>). <c>env add --extends</c> sets it to the new environment's
    /// name. Null (the default) names each job after its service.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobPrefix { get; set; }

    public List<string> Datacenters { get; set; } = ["dc1"];
    public NomadDeploymentMode DeploymentMode { get; set; } = NomadDeploymentMode.Docker;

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

    /// <summary>
    /// Service registration provider. Defaults to "nomad" (built-in service catalog).
    /// Set to "consul" to register with Consul instead.
    /// </summary>
    public string ServiceProvider { get; set; } = "nomad";

    /// <summary>
    /// When true, emits a service {} block for each task with bindings.
    /// Defaults to true.
    /// </summary>
    public bool RegisterServices { get; set; } = true;

    /// <summary>
    /// A Nomad client <c>host_network</c> (such as a private network) for the ports of bindings
    /// the AppHost doesn't mark external, so only those marked external listen on the nodes'
    /// default network. Each client needs a host network of this name. Null (the default) puts every
    /// port on the default network. Applies to services on dynamic host ports.
    /// </summary>
    public string? InternalHostNetwork { get; set; }

    /// <summary>
    /// When true, Docker and Podman tasks keep host networking and fixed host ports (from
    /// <see cref="BasePort"/> or the AppHost), as before Deployify used dynamic ports: for a load
    /// balancer or firewall that expects a service on a known port of every node. Two services that
    /// take the same port then never share a node, and canary and blue-green aren't available.
    /// Defaults to false.
    /// </summary>
    public bool FixedPorts { get; set; }

    /// <summary>
    /// Health check type: "tcp" (default) checks the service's port is open, "http" calls
    /// <see cref="HealthCheckPath"/>, "none" registers the service without a check.
    /// TCP is the default because Aspire's ServiceDefaults only map /health in the
    /// Development environment, so an HTTP check fails in a Production container.
    /// With "http", non-HTTP services (Redis, Postgres, …) get a TCP check.
    /// Any other value is an error.
    /// </summary>
    public string HealthCheckType { get; set; } = "tcp";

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
    /// HTTP path used when <see cref="HealthCheckType"/> is "http". Defaults to "/health".
    /// </summary>
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>
    /// Health check interval. Defaults to "10s".
    /// </summary>
    public string HealthCheckInterval { get; set; } = "10s";

    /// <summary>
    /// Health check timeout. Defaults to "2s".
    /// </summary>
    public string HealthCheckTimeout { get; set; } = "2s";

    /// <summary>
    /// How long after a task starts (its image pull included) failed health checks don't restart it, as a Go
    /// duration. Unset by default, which means the update block's <c>healthyDeadline</c> (10m).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HealthCheckGrace { get; set; }

    /// <summary>
    /// Base port for automatic port assignment when Aspire bindings have no containerPort.
    /// Each service binding gets an incrementing port starting from this value.
    /// Defaults to 8080.
    /// </summary>
    public int BasePort { get; set; } = 8080;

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

    /// <summary>Artifact store configuration for raw_exec deployments.</summary>
    public ArtifactStoreConfig? ArtifactStore { get; set; }
}

public enum NomadDeploymentMode
{
    Docker,
    RawExec
}
