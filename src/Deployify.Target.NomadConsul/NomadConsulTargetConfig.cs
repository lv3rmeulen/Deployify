using System.Collections.Generic;
using System.Linq;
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
public sealed class NomadConsulTargetConfig : IJsonOnDeserialized, INomadTargetSettings
{
    // ── Connections ───────────────────────────────────────────────────────────

    /// <summary>How to reach Nomad: <c>"nomad": { "address", "token", "namespace", "region", "caCert", … }</c>.</summary>
    public NomadConnection Nomad { get; set; } = new();

    /// <summary>How to reach Consul: <c>"consul": { "address", "token", "datacenter", "namespace", "caCert", … }</c>.</summary>
    public ConsulConnection Consul { get; set; } = new();

    /// <summary>
    /// Put before the name of every job, with a '-' between (<c>pr-42</c> makes <c>pr-42-api</c>), and so
    /// of its Consul services, variables and host volumes, to keep environments that share a Nomad
    /// namespace or a Consul catalog apart (see <see cref="NomadJobNames"/>). <c>env add --extends</c>
    /// sets it to the new environment's name. Null (the default) names each job after its service.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobPrefix { get; set; }

    /// <summary>Nomad datacenters.</summary>
    public List<string> Datacenters { get; set; } = ["dc1"];

    // The code's view of the two blocks. Not stored: the blocks are.
    [JsonIgnore] public string? NomadAddress { get => Nomad.Address; set => Nomad.Address = value; }
    [JsonIgnore] public string? NomadToken { get => Nomad.Token; set => Nomad.Token = value; }
    [JsonIgnore] public string NomadNamespace { get => Nomad.Namespace ?? "default"; set => Nomad.Namespace = value; }
    [JsonIgnore] public string? NomadRegion { get => Nomad.Region; set => Nomad.Region = value; }
    [JsonIgnore] public string? NomadCaCert { get => Nomad.CaCert; set => Nomad.CaCert = value; }
    [JsonIgnore] public string? NomadCaPath { get => Nomad.CaPath; set => Nomad.CaPath = value; }
    [JsonIgnore] public string? NomadClientCert { get => Nomad.ClientCert; set => Nomad.ClientCert = value; }
    [JsonIgnore] public string? NomadClientKey { get => Nomad.ClientKey; set => Nomad.ClientKey = value; }
    [JsonIgnore] public string? NomadTlsServerName { get => Nomad.TlsServerName; set => Nomad.TlsServerName = value; }
    [JsonIgnore] public bool? NomadTlsSkipVerify { get => Nomad.TlsSkipVerify; set => Nomad.TlsSkipVerify = value; }
    [JsonIgnore] public string? ConsulAddress { get => Consul.Address; set => Consul.Address = value; }
    [JsonIgnore] public string? ConsulToken { get => Consul.Token; set => Consul.Token = value; }
    [JsonIgnore] public string? ConsulNamespace { get => Consul.Namespace; set => Consul.Namespace = value; }
    [JsonIgnore] public string? ConsulDatacenter { get => Consul.Datacenter; set => Consul.Datacenter = value; }
    [JsonIgnore] public string? ConsulCaCert { get => Consul.CaCert; set => Consul.CaCert = value; }
    [JsonIgnore] public string? ConsulCaPath { get => Consul.CaPath; set => Consul.CaPath = value; }
    [JsonIgnore] public string? ConsulClientCert { get => Consul.ClientCert; set => Consul.ClientCert = value; }
    [JsonIgnore] public string? ConsulClientKey { get => Consul.ClientKey; set => Consul.ClientKey = value; }
    [JsonIgnore] public string? ConsulTlsServerName { get => Consul.TlsServerName; set => Consul.TlsServerName = value; }
    [JsonIgnore] public bool? ConsulTlsSkipVerify { get => Consul.TlsSkipVerify; set => Consul.TlsSkipVerify = value; }

    /// <summary>The folder of deployify-state.json, which relative paths above are in. Not stored.</summary>
    [JsonIgnore]
    public string? StateDirectory { get; set; }

    /// <summary>The Nomad address requests go to: <see cref="NomadAddress"/>, NOMAD_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveNomadAddress => ApiConnection.NomadAddress(NomadAddress);

    string INomadTargetSettings.NomadApiAddress => EffectiveNomadAddress;
    string INomadTargetSettings.JobNamespace => NomadNamespace;

    /// <summary>The Consul address requests go to: <see cref="ConsulAddress"/>, CONSUL_HTTP_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveConsulAddress => ApiConnection.ConsulAddress(ConsulAddress);

    // ── The flat keys of earlier versions ─────────────────────────────────────
    // "nomadAddress", "consulToken" and the rest are still read, and never written: a state file
    // that is written again gets the blocks. A block's own setting wins over its flat key.

    private readonly Dictionary<string, (string Key, string Block)> _legacy = new(System.StringComparer.Ordinal);

    /// <summary>The flat keys this config was read with, each with the block setting that replaces it.</summary>
    [JsonIgnore]
    public IReadOnlyList<(string Key, string Replacement)> LegacyKeys
        => [.. _legacy.Values.Select(v => (v.Key, v.Block))];

    private readonly Dictionary<string, object?> _legacyValues = new(System.StringComparer.Ordinal);

    private void Legacy(string key, string block, object? value)
    {
        if (value is not null)
        {
            _legacy[key] = (key, block);
            _legacyValues[key] = value;
        }
    }

    [JsonInclude, JsonPropertyName("NomadAddress"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadAddress { get => null; set => Legacy("nomadAddress", "nomad.address", value); }

    [JsonInclude, JsonPropertyName("NomadToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadToken { get => null; set => Legacy("nomadToken", "nomad.token", value); }

    [JsonInclude, JsonPropertyName("NomadNamespace"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadNamespace { get => null; set => Legacy("nomadNamespace", "nomad.namespace", value); }

    [JsonInclude, JsonPropertyName("NomadRegion"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadRegion { get => null; set => Legacy("nomadRegion", "nomad.region", value); }

    [JsonInclude, JsonPropertyName("NomadCaCert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadCaCert { get => null; set => Legacy("nomadCaCert", "nomad.caCert", value); }

    [JsonInclude, JsonPropertyName("NomadCaPath"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadCaPath { get => null; set => Legacy("nomadCaPath", "nomad.caPath", value); }

    [JsonInclude, JsonPropertyName("NomadClientCert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadClientCert { get => null; set => Legacy("nomadClientCert", "nomad.clientCert", value); }

    [JsonInclude, JsonPropertyName("NomadClientKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadClientKey { get => null; set => Legacy("nomadClientKey", "nomad.clientKey", value); }

    [JsonInclude, JsonPropertyName("NomadTlsServerName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyNomadTlsServerName { get => null; set => Legacy("nomadTlsServerName", "nomad.tlsServerName", value); }

    [JsonInclude, JsonPropertyName("NomadTlsSkipVerify"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private bool? LegacyNomadTlsSkipVerify { get => null; set => Legacy("nomadTlsSkipVerify", "nomad.tlsSkipVerify", value); }

    [JsonInclude, JsonPropertyName("ConsulAddress"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulAddress { get => null; set => Legacy("consulAddress", "consul.address", value); }

    [JsonInclude, JsonPropertyName("ConsulToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulToken { get => null; set => Legacy("consulToken", "consul.token", value); }

    [JsonInclude, JsonPropertyName("ConsulNamespace"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulNamespace { get => null; set => Legacy("consulNamespace", "consul.namespace", value); }

    [JsonInclude, JsonPropertyName("ConsulDatacenter"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulDatacenter { get => null; set => Legacy("consulDatacenter", "consul.datacenter", value); }

    [JsonInclude, JsonPropertyName("ConsulCaCert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulCaCert { get => null; set => Legacy("consulCaCert", "consul.caCert", value); }

    [JsonInclude, JsonPropertyName("ConsulCaPath"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulCaPath { get => null; set => Legacy("consulCaPath", "consul.caPath", value); }

    [JsonInclude, JsonPropertyName("ConsulClientCert"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulClientCert { get => null; set => Legacy("consulClientCert", "consul.clientCert", value); }

    [JsonInclude, JsonPropertyName("ConsulClientKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulClientKey { get => null; set => Legacy("consulClientKey", "consul.clientKey", value); }

    [JsonInclude, JsonPropertyName("ConsulTlsServerName"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private string? LegacyConsulTlsServerName { get => null; set => Legacy("consulTlsServerName", "consul.tlsServerName", value); }

    [JsonInclude, JsonPropertyName("ConsulTlsSkipVerify"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    private bool? LegacyConsulTlsSkipVerify { get => null; set => Legacy("consulTlsSkipVerify", "consul.tlsSkipVerify", value); }

    /// <summary>Fills each block setting that is left out from its flat key, once the whole object is read.</summary>
    void IJsonOnDeserialized.OnDeserialized()
    {
        Nomad.Address ??= Value<string>("nomadAddress");
        Nomad.Token ??= Value<string>("nomadToken");
        Nomad.Namespace ??= Value<string>("nomadNamespace");
        Nomad.Region ??= Value<string>("nomadRegion");
        Nomad.CaCert ??= Value<string>("nomadCaCert");
        Nomad.CaPath ??= Value<string>("nomadCaPath");
        Nomad.ClientCert ??= Value<string>("nomadClientCert");
        Nomad.ClientKey ??= Value<string>("nomadClientKey");
        Nomad.TlsServerName ??= Value<string>("nomadTlsServerName");
        Nomad.TlsSkipVerify ??= (bool?)_legacyValues.GetValueOrDefault("nomadTlsSkipVerify");
        Consul.Address ??= Value<string>("consulAddress");
        Consul.Token ??= Value<string>("consulToken");
        Consul.Namespace ??= Value<string>("consulNamespace");
        Consul.Datacenter ??= Value<string>("consulDatacenter");
        Consul.CaCert ??= Value<string>("consulCaCert");
        Consul.CaPath ??= Value<string>("consulCaPath");
        Consul.ClientCert ??= Value<string>("consulClientCert");
        Consul.ClientKey ??= Value<string>("consulClientKey");
        Consul.TlsServerName ??= Value<string>("consulTlsServerName");
        Consul.TlsSkipVerify ??= (bool?)_legacyValues.GetValueOrDefault("consulTlsSkipVerify");

        T? Value<T>(string key) where T : class => _legacyValues.GetValueOrDefault(key) as T;
    }

    // ── Mesh behavior ────────────────────────────────────────────────────────

    /// <summary>
    /// Base port for Consul Connect upstream listeners inside the task group.
    /// Each dependency gets an incrementing port starting here, skipping the group's own ports.
    /// Default: 15000, below Nomad's dynamic port range (20000–32000): the Connect sidecar listens
    /// on a port from that range in the same network namespace, so an upstream there can clash with it.
    /// </summary>
    public int UpstreamBasePort { get; set; } = 15000;

    /// <summary>
    /// Whether to expose services externally via an Ingress Gateway.
    /// When true, an ingress gateway service block is emitted for every
    /// service that has HTTP bindings.
    /// </summary>
    public bool EnableIngressGateway { get; set; } = false;

    /// <summary>
    /// Name of the Consul ingress gateway, and of the job that runs it. Only used when
    /// <see cref="EnableIngressGateway"/> is true; empty means <see cref="ConsulJobGenerator.IngressJobName"/>.
    /// </summary>
    public string IngressGatewayName { get; set; } = ConsulJobGenerator.IngressJobName;

    // ── Resource defaults ─────────────────────────────────────────────────────

    public int DefaultCpu { get; set; } = 256;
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
    /// "none". With "http", non-HTTP services get a TCP check. TCP is the default because
    /// Aspire's ServiceDefaults only map /health in the Development environment.
    /// Any other value is an error.
    /// </summary>
    public string HealthCheckType { get; set; } = "tcp";

    /// <summary>
    /// Emits <c>auto_revert = true</c> in every job's update block, so Nomad goes back to the
    /// last stable job version by itself when a deployment fails. Defaults to true.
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
    /// Base port for services whose Aspire bindings carry no port. Defaults to 8080.
    /// </summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>HTTP path used when <see cref="HealthCheckType"/> is "http".</summary>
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
