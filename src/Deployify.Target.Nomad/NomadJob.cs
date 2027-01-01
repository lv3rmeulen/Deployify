using System.Collections.Generic;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Nomad;

public sealed class NomadJob : INomadJobModel
{
    /// <summary>The service: the Aspire resource's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The job's ID in Nomad, and the name it registers its service under (see <see cref="NomadJobNames"/>).</summary>
    public string JobId { get => field ?? Name; set; }
    public string? Image { get; set; }
    public string? ImageTag { get; set; }
    public int Count { get; set; } = 1;
    public DeploymentMode Mode { get; set; } = DeploymentMode.Docker;
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    /// <summary>
    /// Env vars that hold another service's address (see <see cref="ServiceDiscovery"/>).
    /// They are written by the task's template block, which looks the address up at runtime.
    /// </summary>
    public Dictionary<string, string> DiscoveredEnv { get; set; } = [];

    /// <summary>The services (job IDs) set to run no instance (<c>count: 0</c>), whose address the task doesn't wait for.</summary>
    public IReadOnlySet<string> StoppedServices { get; set; } = new HashSet<string>();
    public List<NomadPort> Ports { get; set; } = [];

    /// <summary>The AppHost's probes, at most one of each type. See <see cref="NomadProbes"/>.</summary>
    public List<NomadProbe> Probes { get; set; } = [];
    public List<string> Dependencies { get; set; } = [];

    /// <summary>The AppHost's entrypoint (<c>WithEntrypoint</c>), or null for the image's.</summary>
    public string? Entrypoint { get; set; }

    /// <summary>Container arguments from the manifest (placeholders already resolved).</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Host volumes the task mounts (see <see cref="NomadVolumes"/>).</summary>
    public List<NomadVolume> Volumes { get; set; } = [];

    /// <summary>True for Aspire project resources (built by deployify publish).</summary>
    public bool IsProject { get; set; }

    /// <summary>
    /// When true the task uses host networking (network_mode = "host"): ports are bound
    /// directly on the host. Services find each other through the service catalog
    /// (see <see cref="ServiceDiscovery"/>).
    /// </summary>
    public bool UseHostNetwork { get; set; }

    /// <summary>
    /// When true the task gets dynamic host ports mapped to its container ports, which callers look up
    /// with the address (see <see cref="ServiceDiscovery"/>). Otherwise its host ports are fixed.
    /// </summary>
    public bool DynamicPorts { get; set; }

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }
    /// <summary>The protocol the sidecar speaks to the app; null for HTTP, Dapr's default. See <see cref="Deployify.Core.Models.DaprEndpoint"/>.</summary>
    public string? DaprAppProtocol { get; set; }
    public DaprSidecarPorts DaprPorts { get; set; } = new(3500, 50001, DaprSidecar.BaseMetricsPort);
    public DaprFiles DaprFiles { get; set; } = DaprFiles.None;
    public string DaprVersion { get; set; } = "latest";

    // ── Raw exec artifact ─────────────────────────────────────────────────────
    /// <summary>
    /// Download URL populated after <c>deployify package</c> uploads the zip.
    /// When set, the job downloads it with an artifact (GetterSource).
    /// </summary>
    public string? ArtifactUrl { get; set; }

    /// <summary>The artifact's checksum (<c>sha256:&lt;hex&gt;</c>), which Nomad checks the download against.</summary>
    public string? ArtifactChecksum { get; set; }
}

public sealed class NomadPort
{
    public string Label { get; set; } = string.Empty;
    public int? Static { get; set; }
    public int? To { get; set; }

    /// <summary>The client host network a dynamic port binds on; null for the default one.</summary>
    public string? HostNetwork { get; set; }

    /// <summary>Aspire marked the binding external (meant to be reached from outside).</summary>
    public bool IsExternal { get; set; }

    /// <summary>The binding carries HTTP traffic (decides the health check type).</summary>
    public bool IsHttp { get; set; }

    /// <summary>The binding is a UDP port, which has no health check: Nomad and Consul can't check one.</summary>
    public bool IsUdp { get; set; }
}
