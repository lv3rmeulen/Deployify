using System.Collections.Generic;
using Deployify.Core.Models;

namespace Deployify.Target.Compose;

/// <summary>
/// Docker Compose-specific settings stored under targetConfig["compose"]
/// in deployify-state.json.
/// </summary>
public sealed class ComposeTargetConfig
{
    /// <summary>
    /// Project name — used as the Compose project name and as the shared network name.
    /// Defaults to "deployify".
    /// </summary>
    public string ProjectName { get; set; } = "deployify";

    /// <summary>
    /// Working directory where compose files are written and docker compose is run from.
    /// Relative to the AppHost directory.
    /// </summary>
    public string OutputPath { get; set; } = "compose-output";

    /// <summary>
    /// Whether to generate a merged compose.yml that includes all services.
    /// Always written alongside the per-service files.
    /// </summary>
    public bool GenerateMergedFile { get; set; } = true;

    /// <summary>
    /// Default restart policy for all services.
    /// </summary>
    public string RestartPolicy { get; set; } = "unless-stopped";

    /// <summary>
    /// Write a healthcheck for each service the AppHost gives a health probe (<c>WithHttpProbe</c>). Off by default:
    /// Compose runs the check inside the container, where it needs a shell (see <see cref="HttpProbes.ShellCommand"/>).
    /// A container without one, such as a chiseled .NET image, would always be unhealthy.
    /// </summary>
    public bool GenerateHealthChecks { get; set; } = false;

    /// <summary>Base port for services whose Aspire bindings carry no port.</summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>
    /// Also publish the endpoints the AppHost doesn't mark external (a database's, an internal API's),
    /// on the host's loopback address (<c>127.0.0.1</c>) only, for tools on the Docker host. Off by
    /// default: services reach each other over the project network without published ports, and
    /// only external endpoints (<c>WithExternalHttpEndpoints</c>) are published, on every address.
    /// </summary>
    public bool PublishInternalPorts { get; set; } = false;

    /// <summary>
    /// Generate an .env file alongside the compose files.
    /// </summary>
    public bool GenerateEnvFile { get; set; } = true;

    /// <summary>
    /// Generate Compose profiles: "dev" and "prod".
    /// Project services get "prod", infrastructure (containers) get both.
    /// </summary>
    public bool GenerateProfiles { get; set; } = true;

    /// <summary>
    /// Named volumes to declare at the top level.
    /// Keyed by volume name, value is the driver (null = default local).
    /// </summary>
    public Dictionary<string, string?> Volumes { get; set; } = [];

    /// <summary>
    /// Per-service bind mount overrides. Key = service name, value = list of "host:container" paths.
    /// </summary>
    public Dictionary<string, List<string>> BindMounts { get; set; } = [];
}
