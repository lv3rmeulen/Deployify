using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Deployify.Target.Nomad;

/// <summary>
/// Nomad-specific settings stored under targetConfig["nomad"] in deployify-state.json.
/// </summary>
public sealed class NomadTargetConfig : NomadTargetConfigBase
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

    /// <summary>The address requests go to: <see cref="Address"/>, NOMAD_ADDR or localhost.</summary>
    [JsonIgnore]
    public string EffectiveAddress => ApiConnection.NomadAddress(Address);

    [JsonIgnore]
    public override string NomadApiAddress => EffectiveAddress;

    [JsonIgnore]
    public override string JobNamespace => Namespace;

    /// <summary>
    /// Nomad ACL token. Prefer <c>"env:VAR_NAME"</c>; when unset, NOMAD_TOKEN is used.
    /// </summary>
    public string? Token { get; set; }

    public string Namespace { get; set; } = "default";

    public NomadDeploymentMode DeploymentMode { get; set; } = NomadDeploymentMode.Docker;

    /// <summary>
    /// Service registration provider. Defaults to "nomad" (built-in service catalog).
    /// Set to "consul" to register with Consul instead.
    /// </summary>
    public string ServiceProvider { get; set; } = "nomad";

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

    /// <summary>Artifact store configuration for raw_exec deployments.</summary>
    public ArtifactStoreConfig? ArtifactStore { get; set; }
}

public enum NomadDeploymentMode
{
    Docker,
    RawExec
}
