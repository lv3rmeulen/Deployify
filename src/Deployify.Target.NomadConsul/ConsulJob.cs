using System.Collections.Generic;
using Deployify.Core.Expressions;
using Deployify.Target.Nomad;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Internal model for a single Nomad job running inside the Consul service mesh.
///
/// Key differences from a plain NomadJob:
/// - Network mode is always "bridge" (required for Connect sidecars).
/// - Ports are not exposed on the host; the container port is referenced
///   by name inside the sidecar service.
/// - Dependencies are rendered as upstream stanzas, each bound to a
///   loopback port inside the task group so the service can reach peers
///   via localhost:&lt;upstream-port&gt;.
/// </summary>
public sealed class ConsulJob : INomadJobModel
{
    /// <summary>The service: the Aspire resource's name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The job's ID in Nomad, and the Consul service it registers (see <see cref="NomadJobNames"/>).</summary>
    public string JobId { get => field ?? Name; set; }

    public string? Image { get; set; }
    public string? ImageTag { get; set; }
    public int Count { get; set; } = 1;

    /// <summary>Environment variables injected into the task.</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    /// <summary>
    /// Bindings from the Aspire manifest — used to build the Consul service port
    /// and, when <see cref="ExposeViaIngressGateway"/> is true, the ingress listener.
    /// </summary>
    public List<ConsulPort> Ports { get; set; } = [];

    /// <summary>The AppHost's probes, at most one of each type. See <see cref="NomadProbes"/>.</summary>
    public List<NomadProbe> Probes { get; set; } = [];

    /// <summary>
    /// Names of other services this job depends on. Each entry becomes a
    /// Connect upstream stanza bound to a loopback port inside the group.
    /// </summary>
    public List<string> Dependencies { get; set; } = [];

    /// <summary>
    /// Resolved upstream entries: (service name → local loopback port).
    /// Populated by <see cref="ConsulJobGenerator"/> so that env vars can be
    /// injected and the Connect upstreams can be written.
    /// </summary>
    public List<ConsulUpstream> Upstreams { get; set; } = [];

    /// <summary>Whether this service should be exposed via the Ingress Gateway.</summary>
    public bool ExposeViaIngressGateway { get; set; }

    /// <summary>True for project.v0 resources; false for container.v0.</summary>
    public bool IsProjectService { get; set; }

    /// <summary>The AppHost's entrypoint (<c>WithEntrypoint</c>), or null for the image's.</summary>
    public string? Entrypoint { get; set; }

    /// <summary>Container arguments from the manifest (placeholders already resolved).</summary>
    public List<string> Args { get; set; } = [];

    /// <summary>Host volumes the task mounts (see <see cref="Deployify.Target.Nomad.NomadVolumes"/>).</summary>
    public List<Deployify.Target.Nomad.NomadVolume> Volumes { get; set; } = [];

    /// <summary>
    /// True for the single synthetic job that runs the Consul ingress gateway in front of
    /// every service with <see cref="ExposeViaIngressGateway"/> set.
    /// </summary>
    public bool IsIngressGateway { get; set; }

    /// <summary>Listeners of the ingress gateway job: one per external HTTP endpoint.</summary>
    public List<IngressListener> IngressListeners { get; set; } = [];

    /// <summary>Path written by the generator, set after WriteJobAsync.</summary>
    public string? JobFilePath { get; set; }

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }
    /// <summary>The protocol the sidecar speaks to the app; null for HTTP, Dapr's default. See <see cref="Deployify.Core.Models.DaprEndpoint"/>.</summary>
    public string? DaprAppProtocol { get; set; }
    public DaprSidecarPorts DaprPorts { get; set; } = new(3500, 50001, DaprSidecar.BaseMetricsPort);
    public DaprFiles DaprFiles { get; set; } = DaprFiles.None;
    public string DaprVersion { get; set; } = "latest";
}

/// <summary>A single port binding from the Aspire manifest.</summary>
public sealed class ConsulPort
{
    public string Label { get; set; } = string.Empty;

    /// <summary>The Connect service the binding registers as: the job's ID for its first, <c>{job}-{binding}</c> for the others.</summary>
    public string ServiceName { get; set; } = string.Empty;

    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "tcp";

    /// <summary>The binding carries HTTP traffic (decides the health check type).</summary>
    public bool IsHttp { get; set; }

    /// <summary>The binding is a UDP port, which has no health check, and which Connect doesn't carry.</summary>
    public bool IsUdp { get; set; }
}

/// <summary>One ingress gateway listener forwarding a host port to a mesh service.</summary>
public sealed class IngressListener
{
    public string ServiceName { get; set; } = string.Empty;
    public int Port { get; set; }
}

/// <summary>
/// A resolved upstream dependency: the remote service name and the local
/// loopback port Nomad will bind for it inside the task group.
/// </summary>
public sealed class ConsulUpstream
{
    /// <summary>The upstream Consul service name.</summary>
    public string DestinationName { get; set; } = string.Empty;

    /// <summary>The loopback port inside the allocation, e.g. 20000.</summary>
    public int LocalBindPort { get; set; }
}
