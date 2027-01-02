using System.Collections.Generic;
using Deployify.Core.Expressions;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// Internal model representing a single ECS service + task definition,
/// derived from an Aspire resource.
/// </summary>
public sealed class EcsService
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Full image reference, e.g. 123456789.dkr.ecr.us-east-1.amazonaws.com/myapp/api:v1</summary>
    public string? Image { get; set; }

    public string ImageTag { get; set; } = "latest";

    public int DesiredCount { get; set; } = 1;

    /// <summary>
    /// Whether the count comes from the service itself (its <c>count</c> or the AppHost's <c>WithReplicas</c>), so every
    /// deploy sets it. A count from <c>defaultDesiredCount</c> only goes to a new service: an existing one keeps the count
    /// autoscaling or somebody gave it.
    /// </summary>
    public bool CountIsSet { get; set; }

    public int Cpu { get; set; } = 256;

    public int Memory { get; set; } = 512;

    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    public List<EcsPortMapping> PortMappings { get; set; } = [];

    public List<string> Dependencies { get; set; } = [];

    public bool IsProjectService { get; set; }

    /// <summary>The AppHost's probe the container's health check makes, or null for no health check.</summary>
    public Deployify.Core.Models.HttpProbe? HealthCheck { get; set; }

    /// <summary>The seconds the AppHost's startup probe gives the service, in which a failed check doesn't count.</summary>
    public long StartSeconds { get; set; }

    /// <summary>Path of the generated task definition JSON file.</summary>
    public string? TaskDefinitionPath { get; set; }

    /// <summary>The service's rollout strategy, run by ECS itself (see <see cref="EcsStrategies"/>).</summary>
    public Deployify.Core.Models.RolloutStrategy Rollout { get; set; } = Deployify.Core.Models.RolloutStrategy.Rolling;

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }
    /// <summary>The protocol the sidecar speaks to the app; null for HTTP, Dapr's default. See <see cref="Deployify.Core.Models.DaprEndpoint"/>.</summary>
    public string? DaprAppProtocol { get; set; }
    public int DaprHttpPort { get; set; } = 3500;
    public int DaprGrpcPort { get; set; } = 50001;
    public string DaprVersion { get; set; } = "latest";

    /// <summary>The Dapr component files that go into the task (see <see cref="EcsDaprComponents"/>).</summary>
    public IReadOnlyList<(string Name, string Content)> DaprComponents { get; set; } = [];
}

public sealed class EcsPortMapping
{
    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "tcp";
    public string Name { get; set; } = string.Empty;
    /// <summary>Whether the AppHost's endpoint carries HTTP.</summary>
    public bool IsHttp { get; set; }

    /// <summary>Whether the AppHost's endpoint is external (<c>WithExternalHttpEndpoints</c>): reachable from outside the VPC.</summary>
    public bool IsExternal { get; set; }
}
