using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deployify.Core.Models;

namespace Deployify.Target.Radius;

/// <summary>
/// Radius settings, stored under <c>TargetConfig["radius"]</c> in deployify-state.json.
/// Deployify drives the <c>rad</c> CLI, so how it reaches the control plane (which cluster, which
/// credentials) is whatever <c>rad</c> is set up for; nothing secret is stored here.
/// </summary>
/// <remarks>
/// Radius resource names are unique per resource group, so give each Deployify environment its own
/// <see cref="Group"/> (or its own service names). Deployify treats the Radius application
/// <see cref="EffectiveApplicationName"/> as its own: it creates it, and <c>destroy</c> and
/// <c>apply --prune</c> remove the containers in it.
/// </remarks>
public sealed class RadiusTargetConfig
{
    public const string Key = "radius";

    /// <summary>
    /// The Radius application the environment deploys to: lowercase letters, digits and '-',
    /// starting with a letter, at most 63 characters. Defaults to <c>deployify-{environment}</c>.
    /// </summary>
    public string? ApplicationName { get; set; }

    /// <summary>Radius environment the application is deployed into (<c>rad deploy -e</c>). Null uses the workspace's default.</summary>
    public string? Environment { get; set; }

    /// <summary>Radius resource group (<c>-g</c>). Null uses the workspace's default.</summary>
    public string? Group { get; set; }

    /// <summary>Radius workspace (<c>-w</c>). Null uses the current one.</summary>
    public string? Workspace { get; set; }

    /// <summary>The rad executable. Default <c>rad</c>, found on PATH.</summary>
    public string RadPath { get; set; } = "rad";

    /// <summary>
    /// Kubernetes namespace for the application's objects (the <c>kubernetesNamespace</c> extension).
    /// Null lets Radius choose.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// The Bicep line that loads Radius's types. <c>extension radius</c> suits current Radius
    /// releases; older ones need <c>import radius as radius</c>.
    /// </summary>
    public string BicepExtension { get; set; } = "extension radius";

    /// <summary>
    /// Write a <c>bicepconfig.json</c> next to the generated Bicep file when the output folder has
    /// none, pointing the <c>radius</c> extension at Radius's published types. Turn off when your
    /// own bicepconfig.json is found another way.
    /// </summary>
    public bool WriteBicepConfig { get; set; } = true;

    /// <summary>Replicas of every service without an override.</summary>
    public int DefaultReplicas { get; set; } = 1;

    /// <summary>
    /// Public host name of the gateway (<c>fullyQualifiedHostname</c>). Null lets Radius assign one.
    /// </summary>
    public string? GatewayHostname { get; set; }

    /// <summary>Per-service settings, keyed by Aspire resource name.</summary>
    public Dictionary<string, RadiusServiceConfig> Services { get; set; } = [];

    /// <summary>How long apply waits for <c>rad deploy</c>, in minutes.</summary>
    public int DeployTimeoutMinutes { get; set; } = 30;

    /// <summary>The Deployify environment this config belongs to. Filled in from the environment's name.</summary>
    [JsonIgnore]
    public string? DeployifyEnvironment { get; set; }

    /// <summary>The application name to use: <see cref="ApplicationName"/>, or one made from the environment's name.</summary>
    [JsonIgnore]
    public string EffectiveApplicationName
        => !string.IsNullOrWhiteSpace(ApplicationName)
            ? ApplicationName
            : Names.Resource($"deployify-{DeployifyEnvironment ?? throw new MissingEnvironmentNameException($"{Key}.{nameof(ApplicationName)}")}");

    /// <summary>
    /// The <c>-w</c>, <c>-g</c> and (when <paramref name="withEnvironment"/>) <c>-e</c> arguments
    /// that scope a <c>rad</c> command.
    /// </summary>
    public List<string> Scope(bool withEnvironment)
    {
        var args = new List<string>();
        if (!string.IsNullOrWhiteSpace(Workspace))
        {
            args.AddRange(["--workspace", Workspace]);
        }

        if (!string.IsNullOrWhiteSpace(Group))
        {
            args.AddRange(["--group", Group]);
        }

        if (withEnvironment && !string.IsNullOrWhiteSpace(Environment))
        {
            args.AddRange(["--environment", Environment]);
        }

        return args;
    }

    public static RadiusTargetConfig From(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue(Key, out var raw) && raw is JsonElement el
            ? el.Deserialize<RadiusTargetConfig>(TargetConfigJsonOptions.Default) ?? new RadiusTargetConfig()
            : new RadiusTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        if (string.IsNullOrWhiteSpace(cfg.RadPath))
        {
            cfg.RadPath = "rad";
        }

        return cfg;
    }

    /// <summary>The names of the configured services that aren't in <paramref name="known"/>.</summary>
    public IEnumerable<string> UnknownServices(IEnumerable<string> known)
    {
        var set = known.ToHashSet(System.StringComparer.Ordinal);
        return Services.Keys.Where(k => !set.Contains(k));
    }
}

public sealed class RadiusServiceConfig
{
    /// <summary>Replicas. A serviceOverrides Count wins over this.</summary>
    public int? Replicas { get; set; }

    /// <summary>
    /// The public path prefix of a service with an external HTTP binding. Defaults to <c>/</c>
    /// for the only (or first) external service and <c>/{name}</c> for the others.
    /// </summary>
    public string? Route { get; set; }

    /// <summary>HTTP path Radius probes for readiness, e.g. <c>/health</c>. Null: no probe.</summary>
    public string? HealthCheckPath { get; set; }
}
