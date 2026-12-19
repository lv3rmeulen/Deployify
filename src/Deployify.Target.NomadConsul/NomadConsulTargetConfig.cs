using System.Collections.Generic;
using System.Text.Json.Serialization;
using Deployify.Target.Nomad;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Configuration for the Nomad + Consul Connect service mesh target.
/// Stored under targetConfig["nomadconsul"] in deployify-state.json.
///
/// Nomad settings are used to submit jobs; Consul settings are used to
/// verify the Consul agent is reachable and to configure service registration.
/// </summary>
public sealed class NomadConsulTargetConfig
{
    // ── Nomad ─────────────────────────────────────────────────────────────────

    /// <summary>Nomad API address. When unset, NOMAD_ADDR is used, else http://localhost:4646.</summary>
    public string? NomadAddress { get; set; }

    /// <summary>Nomad region (a multi-region federation). When unset, NOMAD_REGION is used, else the server's.</summary>
    public string? NomadRegion { get; set; }

    // Nomad TLS, as the Nomad target's caCert, caPath, clientCert, clientKey, tlsServerName and
    // tlsSkipVerify, with the same NOMAD_* fallbacks. Paths are relative to deployify-state.json's folder.
    public string? NomadCaCert { get; set; }
    public string? NomadCaPath { get; set; }
    public string? NomadClientCert { get; set; }
    public string? NomadClientKey { get; set; }
    public string? NomadTlsServerName { get; set; }
    public bool? NomadTlsSkipVerify { get; set; }

    /// <summary>Nomad ACL token. Prefer "env:VAR_NAME"; when unset, NOMAD_TOKEN is used.</summary>
    public string? NomadToken { get; set; }

    /// <summary>Nomad namespace for all jobs.</summary>
    public string NomadNamespace { get; set; } = "default";

    /// <summary>Nomad datacenters.</summary>
    public List<string> Datacenters { get; set; } = ["dc1"];

    // ── Consul ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Consul HTTP API address. When unset, CONSUL_HTTP_ADDR is used (with CONSUL_HTTP_SSL for its
    /// scheme when it has none), else http://localhost:8500.
    /// </summary>
    public string? ConsulAddress { get; set; }

    // Consul TLS, each when unset from CONSUL_CACERT, CONSUL_CAPATH, CONSUL_CLIENT_CERT,
    // CONSUL_CLIENT_KEY and CONSUL_TLS_SERVER_NAME; CONSUL_HTTP_SSL_VERIFY=false skips verification.
    // Paths are relative to deployify-state.json's folder.
    public string? ConsulCaCert { get; set; }
    public string? ConsulCaPath { get; set; }
    public string? ConsulClientCert { get; set; }
    public string? ConsulClientKey { get; set; }
    public string? ConsulTlsServerName { get; set; }
    public bool? ConsulTlsSkipVerify { get; set; }

    /// <summary>The folder of deployify-state.json, which relative paths above are in. Not stored.</summary>
    [JsonIgnore]
    public string? StateDirectory { get; set; }

    /// <summary>The Nomad address requests go to: <see cref="NomadAddress"/>, NOMAD_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveNomadAddress => ApiConnection.NomadAddress(NomadAddress);

    /// <summary>The Consul address requests go to: <see cref="ConsulAddress"/>, CONSUL_HTTP_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveConsulAddress => ApiConnection.ConsulAddress(ConsulAddress);

    /// <summary>Consul ACL token. Prefer "env:VAR_NAME"; when unset, CONSUL_HTTP_TOKEN is used.</summary>
    public string? ConsulToken { get; set; }

    /// <summary>
    /// Consul datacenter. If null, uses the agent's default datacenter.
    /// </summary>
    public string? ConsulDatacenter { get; set; }

    /// <summary>
    /// Consul admin partition / namespace for Connect-aware services.
    /// Leave null for the default namespace in OSS Consul.
    /// </summary>
    public string? ConsulNamespace { get; set; }

    // ── Mesh behavior ────────────────────────────────────────────────────────

    /// <summary>
    /// Base port for Consul Connect upstream listeners inside the task group.
    /// Each dependency gets an incrementing port starting here.
    /// Default: 20000 (Nomad Connect convention).
    /// </summary>
    public int UpstreamBasePort { get; set; } = 20000;

    /// <summary>
    /// Whether to expose services externally via an Ingress Gateway.
    /// When true, an ingress gateway service block is emitted for every
    /// service that has HTTP bindings.
    /// </summary>
    public bool EnableIngressGateway { get; set; } = false;

    /// <summary>
    /// Name of the Consul Ingress Gateway to register against.
    /// Only used when <see cref="EnableIngressGateway"/> is true.
    /// </summary>
    public string IngressGatewayName { get; set; } = "ingress-gateway";

    // ── Resource defaults ─────────────────────────────────────────────────────

    public int DefaultCpu { get; set; } = 256;
    public int DefaultMemory { get; set; } = 256;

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
    /// agents can pull from it.
    /// </summary>
    public string? RegistryUsername { get; set; }

    /// <summary>
    /// Docker registry password or access token. Prefer "env:VAR_NAME"; when unset,
    /// DEPLOYIFY_REGISTRY_PASSWORD is used.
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

    // ── Service registration ──────────────────────────────────────────────────

    /// <summary>When true, emits a service {} block for each task. Defaults to true.</summary>
    public bool RegisterServices { get; set; } = true;

    /// <summary>
    /// Health check type: "tcp" (default), "http" (calls <see cref="HealthCheckPath"/>) or
    /// "none". Non-HTTP services always get a TCP check. TCP is the default because
    /// Aspire's ServiceDefaults only map /health in the Development environment.
    /// </summary>
    public string HealthCheckType { get; set; } = "tcp";

    /// <summary>
    /// Emits <c>auto_revert = true</c> in every job's update block, so Nomad goes back to the
    /// last stable job version by itself when a deployment fails. Defaults to true.
    /// </summary>
    public bool AutoRevert { get; set; } = true;

    /// <summary>
    /// Base port for services whose Aspire bindings carry no port. Defaults to 8080.
    /// </summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>HTTP path used when <see cref="HealthCheckType"/> is "http".</summary>
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Health check interval. Defaults to "10s".</summary>
    public string HealthCheckInterval { get; set; } = "10s";

    /// <summary>Health check timeout. Defaults to "2s".</summary>
    public string HealthCheckTimeout { get; set; } = "2s";
}
