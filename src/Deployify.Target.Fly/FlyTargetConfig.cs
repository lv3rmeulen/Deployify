using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deployify.Core.Models;

namespace Deployify.Target.Fly;

/// <summary>
/// Fly.io settings, stored under <c>TargetConfig["fly"]</c> in deployify-state.json. The API
/// token is never stored here: it is read from the environment variable named by
/// <see cref="TokenVariable"/>.
/// </summary>
public sealed class FlyTargetConfig
{
    public const string Key = "fly";

    /// <summary>The Fly organization (its slug) the apps and databases are created in.</summary>
    public string Org { get; set; } = "personal";

    /// <summary>Environment variable holding the API token (<c>fly tokens create org</c>).</summary>
    public string TokenVariable { get; set; } = "FLY_API_TOKEN";

    /// <summary>
    /// A name for the app, the first part of every Fly app name. Required: Fly app names are
    /// global across all of Fly, so this is what keeps yours from colliding with someone else's.
    /// </summary>
    public string? Project { get; set; }

    /// <summary>The environment's name in app names. Defaults to the Deployify environment's name.</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Prefix of every app and database name. Defaults to <c>{project}-{environment}-</c>.
    /// Deployify only changes or deletes apps that start with it and that it created.
    /// </summary>
    public string? NamePrefix { get; set; }

    /// <summary>The region new Machines, volumes and databases go to, e.g. <c>ams</c>, <c>iad</c> or <c>syd</c>.</summary>
    public string PrimaryRegion { get; set; } = "iad";

    /// <summary><c>shared</c> or <c>performance</c> CPUs, for every app without its own.</summary>
    public string DefaultCpuKind { get; set; } = "shared";

    /// <summary>CPUs per Machine, for every app without its own.</summary>
    public int DefaultCpus { get; set; } = 1;

    /// <summary>Memory per Machine in MB (a multiple of 256), for every app without its own.</summary>
    public int DefaultMemoryMb { get; set; } = 512;

    /// <summary>Machines per app without an override.</summary>
    public int DefaultInstances { get; set; } = 1;

    /// <summary>How <c>apply</c> replaces the Machines of an app that changed.</summary>
    public FlyUpdateStrategy Strategy { get; set; } = FlyUpdateStrategy.Rolling;

    /// <summary>Where Machines pull the images Deployify builds from.</summary>
    public FlyImageSource Images { get; set; } = FlyImageSource.FlyRegistry;

    /// <summary>Per-app settings, keyed by Aspire resource name.</summary>
    public Dictionary<string, FlyServiceConfig> Services { get; set; } = [];

    /// <summary>How each Postgres container is deployed, keyed by Aspire resource name.</summary>
    public Dictionary<string, FlyDatabaseConfig> Databases { get; set; } = [];

    /// <summary>
    /// Resources whose Fly app already exists in the organization under the name Deployify would
    /// give it, and that Deployify may take over. Without this, Deployify refuses to touch an app
    /// it didn't create.
    /// </summary>
    public List<string> Adopt { get; set; } = [];

    /// <summary>How long <c>apply</c> waits for each app's Machines to become healthy, in minutes.</summary>
    public int DeployTimeoutMinutes { get; set; } = 10;

    /// <summary>How long <c>apply</c> waits for a new Managed Postgres cluster, in minutes.</summary>
    public int DatabaseTimeoutMinutes { get; set; } = 20;

    /// <summary>The Deployify environment this config belongs to. Filled in from the environment's name.</summary>
    [JsonIgnore]
    public string? DeployifyEnvironment { get; set; }

    /// <summary>The environment in names: <see cref="Environment"/>, or the Deployify environment's name.</summary>
    [JsonIgnore]
    public string EffectiveEnvironment
        => !string.IsNullOrWhiteSpace(Environment) ? Environment.Trim() : DeployifyEnvironment ?? throw new MissingEnvironmentNameException("fly.Environment");

    /// <summary>The prefix of every name: <see cref="NamePrefix"/>, or <c>{project}-{environment}-</c>.</summary>
    [JsonIgnore]
    public string EffectivePrefix
        => NamePrefix ?? FlyNames.Clean($"{Project ?? "deployify"}-{EffectiveEnvironment}") + "-";

    /// <summary>What Deployify writes into the ownership marker of every app it creates.</summary>
    [JsonIgnore]
    public string Owner => $"{EffectivePrefix.TrimEnd('-')}";

    /// <summary>The Fly app name of an Aspire resource.</summary>
    public string NameOf(string resource) => EffectivePrefix + FlyNames.Clean(resource);

    public static FlyTargetConfig From(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue(Key, out var raw) && raw is JsonElement el
            ? el.Deserialize<FlyTargetConfig>(TargetConfigJsonOptions.Default) ?? new FlyTargetConfig()
            : new FlyTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        return cfg;
    }

    /// <summary>The API token, or null when the variable isn't set.</summary>
    public string? ReadToken(Func<string, string?>? getVariable = null)
    {
        getVariable ??= System.Environment.GetEnvironmentVariable;
        var value = getVariable(TokenVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>How the Machines of a changed app are replaced. The names follow <c>fly deploy --strategy</c>.</summary>
public enum FlyUpdateStrategy
{
    /// <summary>One Machine at a time, each healthy before the next. A failure puts the updated ones back.</summary>
    Rolling,

    /// <summary>One extra Machine with the new version first; once it is healthy it is removed and a rolling update follows.</summary>
    Canary,

    /// <summary>A full set of new Machines next to the old ones; once all are healthy the old ones are destroyed. Not for apps with a volume.</summary>
    BlueGreen,

    /// <summary>Every Machine at once, without waiting in between.</summary>
    Immediate
}

/// <summary>Where Machines pull the images Deployify builds.</summary>
public enum FlyImageSource
{
    /// <summary>
    /// Fly's own registry: <c>apply</c> copies each built image from <c>ContainerRegistry</c> to
    /// <c>registry.fly.io/{app}</c>, by digest, with crane, skopeo or docker buildx.
    /// </summary>
    FlyRegistry,

    /// <summary>Straight from <c>ContainerRegistry</c>. Fly only pulls public images from other registries.</summary>
    Direct
}

/// <summary>Who can reach an app.</summary>
public enum FlyExposure
{
    /// <summary>Public HTTPS on <c>{app}.fly.dev</c>, plus a private Flycast address.</summary>
    Public,

    /// <summary>Only a private Flycast address: other apps in the organization reach it at <c>{app}.flycast</c>.</summary>
    Private,

    /// <summary>No services: nothing reaches it.</summary>
    None
}

/// <summary>Whether Fly Proxy stops idle Machines.</summary>
public enum FlyAutoStop
{
    Off,
    Stop,
    Suspend
}

public sealed class FlyServiceConfig
{
    /// <summary>
    /// Overrides what the AppHost implies: an external HTTP endpoint makes a public app, other
    /// endpoints a private one, none an app without services.
    /// </summary>
    public FlyExposure? Expose { get; set; }

    /// <summary>Machine count. A serviceOverrides Count wins over this.</summary>
    public int? Instances { get; set; }

    /// <summary>
    /// Regions the Machines are spread over, in turn. Defaults to the primary region. A region
    /// change creates Machines in the new regions before the old ones are destroyed.
    /// </summary>
    public List<string> Regions { get; set; } = [];

    public string? CpuKind { get; set; }

    public int? Cpus { get; set; }

    public int? MemoryMb { get; set; }

    /// <summary>HTTP path Fly checks before a Machine counts as healthy, e.g. <c>/health</c>.</summary>
    public string? HealthCheckPath { get; set; }

    /// <summary>Stop or suspend idle Machines; Fly Proxy starts them again on the next request. Default Off.</summary>
    public FlyAutoStop AutoStop { get; set; } = FlyAutoStop.Off;

    /// <summary>With AutoStop, how many Machines stay running in the primary region.</summary>
    public int? MinMachinesRunning { get; set; }

    /// <summary>Custom domains of a public app. Fly issues a certificate once their DNS records point at the app.</summary>
    public List<string> CustomDomains { get; set; } = [];

    /// <summary>A command run in a temporary Machine with the new image before any Machine is updated, e.g. migrations.</summary>
    public string? ReleaseCommand { get; set; }

    /// <summary>Size of each Machine's volume, for a resource with a volume in the AppHost. Volumes can only grow.</summary>
    public int VolumeSizeGB { get; set; } = 1;

    /// <summary>Where the volume is mounted, overriding the AppHost volume's target path.</summary>
    public string? VolumeMountPath { get; set; }
}

/// <summary>Where a Postgres resource runs.</summary>
public enum FlyDatabaseMode
{
    /// <summary>A Fly Managed Postgres cluster.</summary>
    Managed,

    /// <summary>Keep the container as a private app, with a volume when the AppHost gives it one.</summary>
    Container
}

public sealed class FlyDatabaseConfig
{
    public FlyDatabaseMode Mode { get; set; } = FlyDatabaseMode.Managed;

    /// <summary>The Managed Postgres plan: <c>dev-256</c>, <c>basic</c> (the default), <c>starter</c>, <c>launch</c>, <c>scale</c>.</summary>
    public string? Plan { get; set; }

    /// <summary>The cluster's region. Defaults to the primary region.</summary>
    public string? Region { get; set; }

    /// <summary>Postgres major version. Defaults to the container image's major version, else Fly's default.</summary>
    public string? Version { get; set; }

    /// <summary>Storage in GB. Null keeps the plan's default.</summary>
    public int? DiskSizeGB { get; set; }

    /// <summary>
    /// Connect through the cluster's PgBouncer pooler instead of straight to the primary. The
    /// pooler runs in transaction mode, which some clients and migrations don't support.
    /// </summary>
    public bool UsePooler { get; set; }
}
