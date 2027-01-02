using System.Collections.Generic;
using System.Text.Json.Nodes;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Compose;

/// <summary>
/// Internal model representing a single Docker Compose service,
/// derived from an Aspire resource.
/// </summary>
public sealed class ComposeService
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Full image reference, e.g. registry.example.com/myapp/api</summary>
    public string? Image { get; set; }

    public string ImageTag { get; set; } = "latest";

    public int Replicas { get; set; } = 1;

    /// <summary>Whether <see cref="Replicas"/> is the AppHost's, not a count of the environment.</summary>
    public bool ReplicasFromAppHost { get; set; }

    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    /// <summary>
    /// The container's arguments from the AppHost (<c>WithArgs</c>), resolved. One that contains a secret
    /// parameter is written as a <c>${...}</c> reference, filled from a <c>.env</c> file.
    /// </summary>
    public List<ResolvedValue> Args { get; set; } = [];

    /// <summary>The container's entrypoint from the AppHost (<c>WithEntrypoint</c>), or null for the image's.</summary>
    public ResolvedValue? Entrypoint { get; set; }

    public List<ComposePort> Ports { get; set; } = [];

    /// <summary>The services that start before this one, without circles: see <see cref="ComposeDependencies.Order"/>.</summary>
    public List<string> DependsOn { get; set; } = [];

    /// <summary>The run-once jobs that must have completed before this one starts. Only in portable files: apply runs the jobs itself.</summary>
    internal List<string> AfterJobs { get; } = [];

    /// <summary>Every service this one refers to or waits for.</summary>
    public List<string> Uses { get; set; } = [];

    /// <summary>The files the AppHost puts in the container (<c>WithContainerFiles</c>).</summary>
    public List<ComposeFileEntry> Files { get; set; } = [];

    /// <summary>The volumes and bind mounts the AppHost gives the resource, see <see cref="ComposeVolumes"/>.</summary>
    public List<ComposeMount> Mounts { get; set; } = [];

    /// <summary>Entries from <see cref="ComposeTargetConfig.BindMounts"/>, in Compose's short syntax.</summary>
    public List<string> BindMounts { get; set; } = [];

    public List<string> Profiles { get; set; } = [];

    /// <summary>
    /// The service's own settings as fields of a Compose service, the AppHost's first, then the environment's: see
    /// <see cref="ComposeServiceSettings"/>. Their strings are as the compose file has them.
    /// </summary>
    internal List<JsonObject> Settings { get; } = [];

    /// <summary>The values in <see cref="Settings"/> that hold a secret parameter, which the compose file refers to.</summary>
    internal List<ResolvedValue> SecretSettings { get; } = [];

    /// <summary>True for a run-once job's own compose file.</summary>
    internal bool IsJob { get; set; }

    public string RestartPolicy { get; set; } = "unless-stopped";

    public bool IsProjectService { get; set; }

    /// <summary>The AppHost's probe the container's healthcheck makes, or null for no healthcheck.</summary>
    public HttpProbe? HealthCheck { get; set; }

    /// <summary>The seconds the AppHost's startup probe gives the service, in which a failed healthcheck doesn't count.</summary>
    public long StartSeconds { get; set; }

    /// <summary>Path of the generated per-service compose file.</summary>
    public string? ComposeFilePath { get; set; }

    /// <summary>Path of the generated .env file (if applicable).</summary>
    public string? EnvFilePath { get; set; }

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }
    /// <summary>The protocol the sidecar speaks to the app; null for HTTP, Dapr's default. See <see cref="Deployify.Core.Models.DaprEndpoint"/>.</summary>
    public string? DaprAppProtocol { get; set; }
    public int DaprHttpPort { get; set; } = 3500;
    public int DaprGrpcPort { get; set; } = 50001;
    public string DaprVersion { get; set; } = "latest";
}

/// <summary>A file in a service's container, written as a Compose config.</summary>
/// <param name="Name">The config's name. It changes with the content: Compose only recreates a container when its own settings change.</param>
public sealed record ComposeFileEntry(string Name, string Path, ResolvedValue Content, string Mode, int Uid, int Gid);

public sealed class ComposePort
{
    /// <summary>
    /// The port on the Docker host, when the port is published: see
    /// <see cref="ComposeFileGenerator.AssignHostPorts"/>.
    /// </summary>
    public int HostPort { get; set; }

    /// <summary>The host port the AppHost asks for (<c>port</c> in the manifest), if any.</summary>
    public int? RequestedHostPort { get; set; }

    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "tcp";

    /// <summary>
    /// True when the Aspire endpoint is external (<c>WithExternalHttpEndpoints</c>, or <c>external</c>
    /// in the manifest): only those are published on the host, see <see cref="ComposeFileGenerator.PortMapping"/>.
    /// </summary>
    public bool IsExternal { get; set; }

    /// <summary>
    /// True when the port serves HTTP. Set from the Aspire binding's scheme; when not set
    /// explicitly, falls back to guessing from the port number.
    /// </summary>
    public bool IsHttp
    {
        get => _isHttp ?? ContainerPort is 80 or 443 or 8080 or 8443;
        set => _isHttp = value;
    }

    private bool? _isHttp;
}
