using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deployify.Core.Models;

namespace Deployify.Target.Railway;

/// <summary>
/// Railway settings, stored under <c>TargetConfig["railway"]</c> in deployify-state.json. The API
/// token is never stored here: it is read from <see cref="TokenVariable"/>, or from
/// <c>RAILWAY_TOKEN</c> for a project token.
/// </summary>
public sealed class RailwayTargetConfig
{
    public const string Key = "railway";

    /// <summary>The Railway project to deploy into. Not needed with a project token, which names its own project.</summary>
    public string? ProjectId { get; set; }

    /// <summary>
    /// The Railway environment, by name or ID. Defaults to the Deployify environment's name. It
    /// must exist: Deployify doesn't create Railway environments.
    /// </summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Create the Railway environment when it doesn't exist, as an ephemeral environment, and
    /// delete it again on <c>destroy --volumes</c>. Meant for PR environments: an environment
    /// per pull request that extends a shared one (see the GitHub Action's <c>preview</c> mode).
    /// </summary>
    public bool CreateEnvironment { get; set; }

    /// <summary>
    /// The IaC partial Deployify applies as. Railway records which resources each partial owns,
    /// and Deployify only ever changes or deletes resources its partial owns.
    /// </summary>
    public string Partial { get; set; } = "deployify";

    /// <summary>
    /// Environment variable holding an account or workspace token. A project token goes in
    /// <c>RAILWAY_TOKEN</c> instead, which is used when this variable isn't set.
    /// </summary>
    public string TokenVariable { get; set; } = "RAILWAY_API_TOKEN";

    /// <summary>Region of every service without its own, e.g. <c>europe-west4-drams3a</c>. Null keeps Railway's choice.</summary>
    public string? Region { get; set; }

    /// <summary>Replica count of every service without an override.</summary>
    public int DefaultReplicas { get; set; } = 1;

    /// <summary>Per-service settings, keyed by Aspire resource name.</summary>
    public Dictionary<string, RailwayServiceConfig> Services { get; set; } = [];

    /// <summary>How each Postgres or Redis container is deployed, keyed by Aspire resource name.</summary>
    public Dictionary<string, RailwayDatabaseConfig> Databases { get; set; } = [];

    /// <summary>
    /// Railway buckets (S3-compatible object storage), keyed by bucket name. Deployify creates
    /// them and gives the services that use them their credentials as variables.
    /// </summary>
    public Dictionary<string, RailwayBucketConfig> Buckets { get; set; } = [];

    /// <summary>
    /// Resources that already exist in the Railway environment, unowned, that Deployify may take
    /// over. Without this, Deployify refuses to touch a service of the same name it didn't create.
    /// </summary>
    public List<string> Adopt { get; set; } = [];

    /// <summary>
    /// Environment variable holding <c>username:password</c> for pulling the images Deployify
    /// builds from a private registry.
    /// </summary>
    public string? RegistryCredentialsVariable { get; set; }

    /// <summary>How long apply waits for the change set and the deployments it starts, in minutes.</summary>
    public int DeployTimeoutMinutes { get; set; } = 20;

    /// <summary>The Deployify environment this config belongs to. Filled in from the environment's name.</summary>
    [JsonIgnore]
    public string? DeployifyEnvironment { get; set; }

    /// <summary>The Railway environment to use: <see cref="Environment"/>, or the Deployify environment's name.</summary>
    [JsonIgnore]
    public string EffectiveEnvironment
        => !string.IsNullOrWhiteSpace(Environment) ? Environment.Trim() : DeployifyEnvironment ?? throw new MissingEnvironmentNameException("railway.Environment");

    public static RailwayTargetConfig From(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue(Key, out var raw) && raw is JsonElement el
            ? el.Deserialize<RailwayTargetConfig>(TargetConfigJsonOptions.Default) ?? new RailwayTargetConfig()
            : new RailwayTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        return cfg;
    }

    /// <summary>The token to use and how to send it, or null when neither variable is set.</summary>
    public RailwayToken? ReadToken(Func<string, string?>? getVariable = null)
    {
        getVariable ??= System.Environment.GetEnvironmentVariable;
        if (NonEmpty(getVariable(TokenVariable)) is { } account)
        {
            return new RailwayToken(account, IsProjectToken: false);
        }

        return NonEmpty(getVariable("RAILWAY_TOKEN")) is { } project ? new RailwayToken(project, IsProjectToken: true) : null;

        static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>A Railway token. A project token is sent as <c>Project-Access-Token</c>, any other as a bearer token.</summary>
public sealed record RailwayToken(string Value, bool IsProjectToken);

public sealed class RailwayServiceConfig
{
    /// <summary>Replica count. A serviceOverrides Count wins over this.</summary>
    public int? Replicas { get; set; }

    /// <summary>Region of this service's replicas.</summary>
    public string? Region { get; set; }

    /// <summary>HTTP path Railway checks before a new deployment takes traffic, e.g. <c>/health</c>.</summary>
    public string? HealthCheckPath { get; set; }

    /// <summary>
    /// Whether a service with an external HTTP endpoint gets a Railway-generated public domain.
    /// Default true.
    /// </summary>
    public bool PublicDomain { get; set; } = true;

    /// <summary>Custom domains for the public HTTP endpoint, e.g. <c>shop.example.com</c>. Railway serves them once their DNS records exist.</summary>
    public List<string> CustomDomains { get; set; } = [];

    /// <summary>
    /// Whether external endpoints that aren't HTTP get a public Railway TCP proxy. Default true:
    /// an external endpoint in the AppHost asks to be reachable from outside.
    /// </summary>
    public bool TcpProxy { get; set; } = true;

    /// <summary>Where the service's volume is mounted, overriding the AppHost's target path.</summary>
    public string? VolumeMountPath { get; set; }
}

public sealed class RailwayBucketConfig
{
    /// <summary>Region: <c>sjc</c>, <c>iad</c>, <c>ams</c> or <c>sin</c>. Can't be changed once the bucket exists.</summary>
    public string Region { get; set; } = "iad";

    /// <summary>The services (Aspire resource names) that get the bucket's credentials.</summary>
    public List<string> Services { get; set; } = [];

    /// <summary>
    /// Prefix of the variables: <c>{Prefix}ENDPOINT_URL</c>, <c>{Prefix}ACCESS_KEY_ID</c>,
    /// <c>{Prefix}SECRET_ACCESS_KEY</c>, <c>{Prefix}REGION</c> and <c>{Prefix}BUCKET</c>. The
    /// default, <c>AWS_</c>, is what the AWS SDKs read; give each bucket its own when a service
    /// uses more than one.
    /// </summary>
    public string VariablePrefix { get; set; } = "AWS_";
}

/// <summary>Where a Postgres or Redis resource runs.</summary>
public enum RailwayDatabaseMode
{
    /// <summary>A Railway database (Railway's Postgres or Redis template, with a volume).</summary>
    Railway,

    /// <summary>Keep the container as a plain service. It has no volume, so its data doesn't survive a redeploy.</summary>
    Container
}

public sealed class RailwayDatabaseConfig
{
    public RailwayDatabaseMode Mode { get; set; } = RailwayDatabaseMode.Railway;

    /// <summary>
    /// The image Railway runs, e.g. <c>ghcr.io/railwayapp-templates/postgres-ssl:17</c>. Defaults
    /// to Railway's image for the engine, at the container's major version for Postgres, and to
    /// the container's own image for MySQL and MongoDB.
    /// </summary>
    public string? Image { get; set; }
}
