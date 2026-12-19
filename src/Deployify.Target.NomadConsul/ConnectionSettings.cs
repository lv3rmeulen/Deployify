namespace Deployify.Target.NomadConsul;

/// <summary>
/// How the Nomad + Consul target reaches Nomad: the <c>nomad</c> block of its settings, with the
/// same names as the Nomad target's own settings. Each setting that is left out falls back to the
/// variable the <c>nomad</c> CLI reads (NOMAD_ADDR, NOMAD_TOKEN, NOMAD_REGION, NOMAD_CACERT…).
/// Paths are relative to the folder of deployify-state.json.
/// </summary>
public sealed class NomadConnection
{
    /// <summary>API address. When unset, NOMAD_ADDR is used, else http://localhost:4646.</summary>
    public string? Address { get; set; }

    /// <summary>ACL token. Prefer "env:VAR_NAME"; when unset, NOMAD_TOKEN is used.</summary>
    public string? Token { get; set; }

    /// <summary>Namespace for all jobs; "default" when unset.</summary>
    public string? Namespace { get; set; }

    /// <summary>Region (a multi-region federation). When unset, NOMAD_REGION is used, else the server's.</summary>
    public string? Region { get; set; }

    /// <summary>PEM file of the CA that signed the servers' certificates (NOMAD_CACERT).</summary>
    public string? CaCert { get; set; }

    /// <summary>Folder of PEM CA files (NOMAD_CAPATH).</summary>
    public string? CaPath { get; set; }

    /// <summary>Client certificate, for a cluster that verifies clients (NOMAD_CLIENT_CERT).</summary>
    public string? ClientCert { get; set; }

    /// <summary>Key of <see cref="ClientCert"/>, when the certificate file doesn't hold it (NOMAD_CLIENT_KEY).</summary>
    public string? ClientKey { get; set; }

    /// <summary>Name to expect on the server's certificate, such as server.global.nomad (NOMAD_TLS_SERVER_NAME).</summary>
    public string? TlsServerName { get; set; }

    /// <summary>Don't verify the server's certificate (NOMAD_SKIP_VERIFY). For testing only.</summary>
    public bool? TlsSkipVerify { get; set; }
}

/// <summary>
/// How the Nomad + Consul target reaches Consul: the <c>consul</c> block of its settings. Each
/// setting that is left out falls back to the variable the <c>consul</c> CLI reads
/// (CONSUL_HTTP_ADDR, CONSUL_HTTP_TOKEN, CONSUL_CACERT…). Paths are relative to the folder of
/// deployify-state.json.
/// </summary>
public sealed class ConsulConnection
{
    /// <summary>
    /// HTTP API address. When unset, CONSUL_HTTP_ADDR is used (with CONSUL_HTTP_SSL for its scheme
    /// when it has none), else http://localhost:8500.
    /// </summary>
    public string? Address { get; set; }

    /// <summary>ACL token. Prefer "env:VAR_NAME"; when unset, CONSUL_HTTP_TOKEN is used.</summary>
    public string? Token { get; set; }

    /// <summary>Namespace for Connect-aware services (Consul Enterprise); none in Consul CE.</summary>
    public string? Namespace { get; set; }

    /// <summary>Datacenter; the agent's own when unset.</summary>
    public string? Datacenter { get; set; }

    /// <summary>PEM file of the CA that signed Consul's certificates (CONSUL_CACERT).</summary>
    public string? CaCert { get; set; }

    /// <summary>Folder of PEM CA files (CONSUL_CAPATH).</summary>
    public string? CaPath { get; set; }

    /// <summary>Client certificate, for a Consul that verifies clients (CONSUL_CLIENT_CERT).</summary>
    public string? ClientCert { get; set; }

    /// <summary>Key of <see cref="ClientCert"/> (CONSUL_CLIENT_KEY).</summary>
    public string? ClientKey { get; set; }

    /// <summary>Name to expect on Consul's certificate (CONSUL_TLS_SERVER_NAME).</summary>
    public string? TlsServerName { get; set; }

    /// <summary>Don't verify Consul's certificate (CONSUL_HTTP_SSL_VERIFY=false). For testing only.</summary>
    public bool? TlsSkipVerify { get; set; }
}
