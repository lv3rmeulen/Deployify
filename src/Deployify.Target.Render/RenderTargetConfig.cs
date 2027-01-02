using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deployify.Core.Models;

namespace Deployify.Target.Render;

/// <summary>
/// Render settings, stored under <c>TargetConfig["render"]</c> in deployify-state.json. The API
/// key is never stored here: it is read from the environment variable named by
/// <see cref="TokenVariable"/>.
/// </summary>
public sealed class RenderTargetConfig
{
    public const string Key = "render";

    /// <summary>
    /// The Render workspace (owner ID, <c>tea-…</c> or <c>usr-…</c>). Null uses the only
    /// workspace the API key can see; an API key that sees several needs this set.
    /// </summary>
    public string? OwnerId { get; set; }

    /// <summary>Environment variable holding the API key.</summary>
    public string TokenVariable { get; set; } = "RENDER_API_KEY";

    /// <summary>
    /// The Render project everything is deployed into. Deployify only ever changes or deletes
    /// what is in this project's environment (<see cref="Environment"/>).
    /// </summary>
    public string Project { get; set; } = "deployify";

    /// <summary>The environment in <see cref="Project"/>. Defaults to the Deployify environment's name.</summary>
    public string? Environment { get; set; }

    /// <summary>Create the project and environment on apply when they don't exist. Default true.</summary>
    public bool CreateProject { get; set; } = true;

    /// <summary>
    /// Prefix of every service and database name, so names stay unique in the workspace.
    /// Defaults to <c>{project}-{environment}-</c>.
    /// </summary>
    public string? NamePrefix { get; set; }

    /// <summary>
    /// Region of new services and databases: <c>oregon</c>, <c>ohio</c>, <c>virginia</c>,
    /// <c>frankfurt</c> or <c>singapore</c>. Services only reach each other in the same region,
    /// and Render can't move a service once it exists.
    /// </summary>
    public string Region { get; set; } = "oregon";

    /// <summary>Instance type of every service without its own, e.g. <c>starter</c>, <c>standard</c>, <c>pro</c>.</summary>
    public string DefaultPlan { get; set; } = "starter";

    /// <summary>Instance count of every service without an override.</summary>
    public int DefaultInstances { get; set; } = 1;

    /// <summary>Per-service settings, keyed by Aspire resource name.</summary>
    public Dictionary<string, RenderServiceConfig> Services { get; set; } = [];

    /// <summary>How each Postgres or Redis container is deployed, keyed by Aspire resource name.</summary>
    public Dictionary<string, RenderDatabaseConfig> Databases { get; set; } = [];

    /// <summary>
    /// CIDR blocks allowed to reach the databases from outside Render, e.g. <c>203.0.113.4/32</c>.
    /// Empty (the default) allows only the services on Render's private network.
    /// </summary>
    public List<string> DatabaseIpAllowList { get; set; } = [];

    /// <summary>The name of a registry credential that already exists in the workspace, for pulling private images.</summary>
    public string? RegistryCredential { get; set; }

    /// <summary>
    /// Environment variable holding <c>username:token</c> for pulling the images Deployify
    /// builds. Deployify keeps a registry credential named <c>{prefix}registry</c> up to date with it.
    /// </summary>
    public string? RegistryCredentialsVariable { get; set; }

    /// <summary>
    /// Services that already exist in the workspace, outside the environment, that Deployify may
    /// take over: apply moves them into the environment. Without this, Deployify refuses to touch
    /// a service of the same name it didn't create.
    /// </summary>
    public List<string> Adopt { get; set; } = [];

    /// <summary>How long apply waits for the deploys it starts, in minutes.</summary>
    public int DeployTimeoutMinutes { get; set; } = 20;

    /// <summary>How long apply waits for a new database to become available, in minutes.</summary>
    public int DatabaseTimeoutMinutes { get; set; } = 20;

    /// <summary>The Deployify environment this config belongs to. Filled in from the environment's name.</summary>
    [JsonIgnore]
    public string? DeployifyEnvironment { get; set; }

    /// <summary>The Render environment to use: <see cref="Environment"/>, or the Deployify environment's name.</summary>
    [JsonIgnore]
    public string EffectiveEnvironment
        => !string.IsNullOrWhiteSpace(Environment) ? Environment.Trim() : DeployifyEnvironment ?? throw new MissingEnvironmentNameException("render.Environment");

    /// <summary>The prefix of every name: <see cref="NamePrefix"/>, or <c>{project}-{environment}-</c>.</summary>
    [JsonIgnore]
    public string EffectivePrefix
        => NamePrefix ?? RenderNames.Clean($"{Project}-{EffectiveEnvironment}") + "-";

    /// <summary>The Render name of an Aspire resource.</summary>
    public string NameOf(string resource) => EffectivePrefix + RenderNames.Clean(resource);

    public static RenderTargetConfig From(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue(Key, out var raw) && raw is JsonElement el
            ? el.Deserialize<RenderTargetConfig>(TargetConfigJsonOptions.Default) ?? new RenderTargetConfig()
            : new RenderTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        return cfg;
    }

    /// <summary>The API key, or null when the variable isn't set.</summary>
    public string? ReadToken(Func<string, string?>? getVariable = null)
    {
        getVariable ??= System.Environment.GetEnvironmentVariable;
        var value = getVariable(TokenVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static readonly IReadOnlyList<string> Regions = ["oregon", "ohio", "virginia", "frankfurt", "singapore"];
}

/// <summary>What a resource becomes on Render.</summary>
public enum RenderServiceType
{
    /// <summary>A web service: public HTTPS on a <c>onrender.com</c> subdomain, reachable privately too.</summary>
    Web,

    /// <summary>A private service: only other services in the region reach it.</summary>
    Private,

    /// <summary>A background worker: nothing reaches it.</summary>
    Worker
}

public sealed class RenderServiceConfig
{
    /// <summary>
    /// Overrides what the AppHost implies: an external HTTP endpoint makes a web service, other
    /// endpoints a private service, none a background worker.
    /// </summary>
    public RenderServiceType? Type { get; set; }

    /// <summary>Instance type, e.g. <c>standard</c>. Private services and workers can't be <c>free</c>.</summary>
    public string? Plan { get; set; }

    /// <summary>Instance count. A serviceOverrides Count wins over this.</summary>
    public int? Instances { get; set; }

    /// <summary>HTTP path Render checks before a new deploy takes traffic (web services), e.g. <c>/health</c>.</summary>
    public string? HealthCheckPath { get; set; }

    /// <summary>Custom domains of a web service, e.g. <c>shop.example.com</c>. Render serves them once their DNS records exist.</summary>
    public List<string> CustomDomains { get; set; } = [];

    /// <summary>Whether a web service keeps its <c>onrender.com</c> subdomain. Default true.</summary>
    public bool RenderSubdomain { get; set; } = true;

    /// <summary>Size of the persistent disk, for a resource with a volume in the AppHost. Can only grow.</summary>
    public int DiskSizeGB { get; set; } = 1;

    /// <summary>Where the disk is mounted, overriding the AppHost volume's target path.</summary>
    public string? DiskMountPath { get; set; }

    /// <summary>A command Render runs in a new deploy's image before it takes traffic, e.g. migrations.</summary>
    public string? PreDeployCommand { get; set; }
}

/// <summary>Where a Postgres or Redis resource runs.</summary>
public enum RenderDatabaseMode
{
    /// <summary>A Render Postgres database or a Render Key Value instance.</summary>
    Render,

    /// <summary>Keep the container as a private service, with a disk when the AppHost gives it a volume.</summary>
    Container
}

public sealed class RenderDatabaseConfig
{
    public RenderDatabaseMode Mode { get; set; } = RenderDatabaseMode.Render;

    /// <summary>
    /// The instance type: for Postgres e.g. <c>basic_256mb</c> (the default), <c>basic_1gb</c>
    /// or <c>pro_4gb</c>; for Key Value <c>starter</c> (the default), <c>standard</c>, <c>pro</c>.
    /// </summary>
    public string? Plan { get; set; }

    /// <summary>Postgres major version. Defaults to the container image's major version, else 17.</summary>
    public string? Version { get; set; }

    /// <summary>Postgres storage, in GB. Null keeps Render's default for the plan.</summary>
    public int? DiskSizeGB { get; set; }

    /// <summary>Postgres high availability (a standby). Needs a Pro plan or higher.</summary>
    public bool HighAvailability { get; set; }

    /// <summary>Key Value eviction policy, e.g. <c>allkeys_lru</c> for a cache or <c>noeviction</c> (Render's default) for a queue.</summary>
    public string? MaxmemoryPolicy { get; set; }
}
