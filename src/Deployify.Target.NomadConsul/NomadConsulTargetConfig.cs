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
public sealed class NomadConsulTargetConfig : NomadTargetConfigBase, IJsonOnDeserialized
{
    // ── Connections ───────────────────────────────────────────────────────────

    /// <summary>How to reach Nomad: <c>"nomad": { "address", "token", "namespace", "region", "caCert", … }</c>.</summary>
    public NomadConnection Nomad { get; set; } = new();

    /// <summary>How to reach Consul: <c>"consul": { "address", "token", "datacenter", "namespace", "caCert", … }</c>.</summary>
    public ConsulConnection Consul { get; set; } = new();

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

    /// <summary>The Nomad address requests go to: <see cref="NomadAddress"/>, NOMAD_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveNomadAddress => ApiConnection.NomadAddress(NomadAddress);

    [JsonIgnore]
    public override string NomadApiAddress => EffectiveNomadAddress;

    [JsonIgnore]
    public override string JobNamespace => NomadNamespace;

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
}
