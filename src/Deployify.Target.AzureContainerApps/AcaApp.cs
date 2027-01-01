using System;
using System.Collections.Generic;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Internal model representing a single Azure Container App,
/// derived from an Aspire resource.
/// </summary>
public sealed class AcaApp
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Full image reference, e.g. myregistry.azurecr.io/myapp/api:v1</summary>
    public string? Image { get; set; }

    public string ImageTag { get; set; } = "latest";

    public int MinReplicas { get; set; } = 0;
    public int MaxReplicas { get; set; } = 3;

    public double Cpu { get; set; } = 0.25;
    public string Memory { get; set; } = "0.5Gi";

    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    public List<AcaPort> Ports { get; set; } = [];

    public List<string> Dependencies { get; set; } = [];

    public bool IsProjectService { get; set; }

    public AcaIngressType IngressType { get; set; } = AcaIngressType.External;

    /// <summary>
    /// The service's rollout strategy. Canary and blue-green run the app in multiple-revision mode,
    /// so the old and the new revision can share the traffic.
    /// </summary>
    public RolloutStrategy Rollout { get; set; } = RolloutStrategy.Rolling;

    /// <summary>Path of the generated bicep/json app spec file.</summary>
    public string? SpecFilePath { get; set; }

    /// <summary>The service's own settings, which are laid over its generated spec; null without any.</summary>
    public AcaServiceSettings? Settings { get; set; }

    /// <summary>
    /// Env vars whose value is a secret in a Key Vault of the AppHost's, by its URL. Container Apps reads it with
    /// <see cref="AzureIdentityId"/>; Deployify never has the value.
    /// </summary>
    public Dictionary<string, string> KeyVaultEnv { get; set; } = [];

    /// <summary>Resource ID of the identity that has access to the AppHost's Azure resources; null when the app uses none.</summary>
    public string? AzureIdentityId { get; set; }

    /// <summary>The app's own domains, from its <see cref="Settings"/>.</summary>
    public IReadOnlyList<AcaCustomDomain> CustomDomains { get; set; } = [];

    /// <summary>Why the app can't be deployed with its <see cref="Settings"/>, or null.</summary>
    public string? SettingsProblem { get; set; }

    /// <summary>The container's HTTP probes; Container Apps adds TCP ones for the types that are missing.</summary>
    public IReadOnlyList<AcaProbe> Probes { get; set; } = [];

    /// <summary>
    /// The AppHost's entrypoint, which replaces the image's <c>ENTRYPOINT</c>; null keeps the image's.
    /// Escaped for Container Apps, like <see cref="Args"/>.
    /// </summary>
    public List<string>? Command { get; set; }

    /// <summary>
    /// The AppHost's args, which replace the image's <c>CMD</c>; null keeps the image's. An argument that
    /// holds a secret is <c>$(DEPLOYIFY_ARG_n)</c>, an env var in <see cref="SecretEnv"/>.
    /// </summary>
    public List<string>? Args { get; set; }

    /// <summary>The container's volumes, from the manifest.</summary>
    public List<AcaVolume> Volumes { get; set; } = [];

    /// <summary>The container has bind mounts: files on the deploying machine, which are left out.</summary>
    public bool HasBindMounts { get; set; }

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }

    /// <summary><c>grpc</c> when the app serves its sidecar's calls over gRPC; null for HTTP, Dapr's default.</summary>
    public string? DaprAppProtocol { get; set; }

    /// <summary>Why Container Apps can't run this app's sidecar as the AppHost has it, or null.</summary>
    public string? DaprProblem { get; set; }

    /// <summary>The Dapr app IDs of all this environment's apps, which its Dapr components are scoped to.</summary>
    public IReadOnlyList<string> DaprAppIds { get; set; } = [];
}

public sealed class AcaPort
{
    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "http";
    public string Name { get; set; } = string.Empty;

    /// <summary>True when the port serves HTTP; set from the Aspire binding's scheme.</summary>
    public bool IsHttp
    {
        get => _isHttp ?? (Protocol.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                           || ContainerPort is 80 or 443 or 8080 or 8443);
        set => _isHttp = value;
    }

    private bool? _isHttp;

    /// <summary>Aspire marked the binding external (reachable from outside the environment).</summary>
    public bool IsExternal { get; set; }

    /// <summary>The Aspire binding's scheme (<c>http</c>, <c>https</c>, <c>tcp</c>), when it has one.</summary>
    public string? Scheme { get; set; }

    /// <summary>The Aspire binding's transport: <c>http2</c> for gRPC and other HTTP/2-only services.</summary>
    public string? Transport { get; set; }

    /// <summary>The binding the app's HTTP ingress serves (see <see cref="AcaManifestGenerator.IngressBinding"/>).</summary>
    public bool IsIngress { get; set; }
}
