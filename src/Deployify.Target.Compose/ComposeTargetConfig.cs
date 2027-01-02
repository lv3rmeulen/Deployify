using System.Collections.Generic;
using System.Text.Json.Serialization;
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
    /// Deprecated and not used: the compose files go to the environment's <c>outputPath</c>. A value other
    /// than the default logs a warning. It goes away in a later release.
    /// </summary>
    public string OutputPath { get; set; } = DefaultOutputPath;

    internal const string DefaultOutputPath = "compose-output";

    /// <summary>
    /// Deprecated and ignored: the merged <c>compose.yml</c>, which apply, rollouts and jobs need, is always
    /// written. Setting it to false logs a warning. It goes away in a later release.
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
    /// Named volumes to declare, keyed by name, with their driver (null for Docker's default, local).
    /// A volume from the AppHost with the same name gets that driver. Declaring a volume doesn't mount
    /// it anywhere: a service mounts one through <see cref="BindMounts"/> (<c>"data:/app/data"</c>).
    /// Compose creates each as <c>{projectName}_{name}</c>.
    /// </summary>
    public Dictionary<string, string?> Volumes { get; set; } = [];

    /// <summary>
    /// Extra mounts per service, in Compose's short syntax: <c>"./config:/app/config:ro"</c> for a folder
    /// on the Docker host, <c>"data:/app/data"</c> for a volume from <see cref="Volumes"/>. They come on top
    /// of the volumes and bind mounts the AppHost gives the service.
    /// </summary>
    public Dictionary<string, List<string>> BindMounts { get; set; } = [];

    /// <summary>
    /// Settings for single services, keyed by their Aspire resource name, such as
    /// <c>"services": { "api": { "memory": "512m" } }</c>. They win over what the AppHost sets with
    /// <c>WithDeployifyCompose</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ComposeServiceSettings>? Services { get; set; }
}
