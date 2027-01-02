using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Expressions;
using Deployify.Core.SecretBackends.Vault;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Represents all Kubernetes resources generated for a single Aspire service.
/// Each service gets its own namespace.
/// </summary>
public sealed class KubernetesServiceManifest
{
    /// <summary>
    /// Pod-template annotation of the GitOps targets that changes when the service's secrets do. A
    /// controller applying a commit can't see a Secret, Vault path or Key Vault secret change, but it
    /// rolls the pods when their template does: with this in the commit, it rolls them together with
    /// the rest of the commit, where its health check and Deployify's wait can see it.
    /// </summary>
    public const string SecretsUpdatedAnnotation = "deployify/secrets-updated";

    /// <summary>
    /// When the GitOps targets last changed the service's secrets, written as
    /// <see cref="SecretsUpdatedAnnotation"/>; null leaves it out. The other targets restart the pods
    /// themselves and never set it.
    /// </summary>
    public string? SecretsUpdated { get; set; }

    /// <summary>
    /// Pod-template annotation that holds <see cref="ConfigHash"/>. The pods read the ConfigMap through
    /// <c>envFrom</c>, which a running container never reads again, and a ConfigMap change leaves the pod
    /// template as it was, so nothing would roll. With the hash in the template, new values roll the
    /// pods like any other change: under the health gate, through Helm and through a GitOps
    /// controller, and going back to an earlier template brings back pods that read the earlier values.
    /// </summary>
    public const string ConfigHashAnnotation = "deployify/config-hash";

    /// <summary>
    /// The first 16 hex digits of a SHA-256 of the ConfigMap's data (<see cref="Env"/>); null without a
    /// ConfigMap. That data is plain configuration (values with a secret in them are in
    /// <see cref="SecretEnv"/>), so the hash gives nothing away.
    /// </summary>
    public string? ConfigHash
    {
        get
        {
            if (!HasConfigMap)
            {
                return null;
            }

            // Length-prefixed, so two different maps can't run together into the same text.
            var text = new System.Text.StringBuilder();
            foreach (var (key, value) in Env.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                text.Append(key.Length).Append(':').Append(key).Append(value.Length).Append(':').Append(value);
            }

            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
            return Convert.ToHexStringLower(hash)[..16];
        }
    }

    public string ServiceName { get; set; } = string.Empty;
    public string Namespace { get; set; } = string.Empty;

    /// <summary>
    /// <see cref="Namespace"/> is the environment's one namespace (kubernetes.namespace), shared by
    /// every service: there's no Namespace object to write, and the namespace is claimed, not made.
    /// </summary>
    public bool SharedNamespace { get; set; }

    /// <summary>The environment the shared namespace is claimed for; see <see cref="KubernetesSharedNamespace"/>.</summary>
    public string EnvironmentName { get; set; } = KubernetesSharedNamespace.DefaultEnvironment;
    public string? Image { get; set; }
    public string ImageTag { get; set; } = "latest";
    /// <summary>The number of pods; with an <see cref="Autoscaler"/>, the least it runs.</summary>
    public int Replicas { get; set; } = 1;

    /// <summary>Set for a service whose number of pods follows its load; its Deployment then has no <c>spec.replicas</c>.</summary>
    public KubernetesAutoscaler? Autoscaler { get; set; }
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>
    /// Env vars whose value contains a secret parameter. They are kept out of <see cref="Env"/>
    /// and written the target's own secret way rather than into plain-text artifacts.
    /// </summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];
    public List<KubernetesPort> Ports { get; set; } = [];
    public List<string> Dependencies { get; set; } = [];

    // Resource requests/limits; empty for none
    public string CpuRequest { get; set; } = "100m";
    public string CpuLimit { get; set; } = "500m";
    public string MemoryRequest { get; set; } = "128Mi";
    public string MemoryLimit { get; set; } = "512Mi";

    /// <summary>The service's own settings, in the order they apply: the AppHost's, then the environment's.</summary>
    internal List<KubernetesServiceSettings> Settings { get; } = [];

    // Which optional resources to generate
    public bool HasConfigMap => Env.Count > 0;
    public bool HasSecret => SecretEnv.Count > 0;

    // ── Secrets ───────────────────────────────────────────────────────────────
    /// <summary>Where secret values are kept (secrets.backend).</summary>
    public SecretBackendType SecretBackend { get; set; } = SecretBackendType.Inline;

    /// <summary>True for project resources, which can read a configuration file rendered by the Vault agent.</summary>
    public bool IsProject { get; set; }

    /// <summary>Inline backend: secret values are written to secret.yaml.</summary>
    public bool WritesSecretManifest => HasSecret && SecretBackend == SecretBackendType.Inline;

    /// <summary>
    /// Values come from a Secret applied out of band and referenced with <c>secretKeyRef</c>.
    /// Also used for containers under the Vault backend, since they can't read the agent's
    /// .NET configuration file.
    /// </summary>
    public bool UsesSecretRefs => HasSecret &&
        (SecretBackend is SecretBackendType.KubernetesSecret or SecretBackendType.KeyVault ||
         (SecretBackend == SecretBackendType.Vault && !IsProject));

    /// <summary>
    /// Key Vault: the Secrets Store CSI driver mounts the service's secrets and syncs them into
    /// the <c>{service}-secrets</c> Secret that the env vars reference.
    /// </summary>
    public bool UsesKeyVaultCsi => HasSecret && SecretBackend == SecretBackendType.KeyVault;

    /// <summary>The service needs a ServiceAccount of its own (Vault agent or workload identity).</summary>
    public bool NeedsServiceAccount => UsesVaultAgent ||
        (UsesKeyVaultCsi && KeyVault?.KubernetesIdentity == KeyVaultKubernetesIdentity.WorkloadIdentity);

    /// <summary>Key Vault: settings from secrets.keyVault.</summary>
    public KeyVaultConfig? KeyVault { get; set; }

    /// <summary>Key Vault: name prefix, <c>secretPrefix</c> or <c>deployify-{namespacePrefix}</c>.</summary>
    public string? KeyVaultPrefix { get; set; }

    /// <summary>Key Vault: the vault secret holding each secret parameter, keyed by parameter id.</summary>
    public IReadOnlyDictionary<string, string> KeyVaultObjectNames => KeyVaultPrefix is null
        ? new Dictionary<string, string>()
        : SecretKeys.SecretParameters(SecretEnv.Values).Select(SecretKeys.Id).Distinct()
            .ToDictionary(id => id, id => KeyVaultSecrets.SecretName(KeyVaultPrefix, ServiceName, id), StringComparer.Ordinal);

    /// <summary>Values are rendered into the pod by the Vault Agent Injector.</summary>
    public bool UsesVaultAgent => HasSecret && SecretBackend == SecretBackendType.Vault && IsProject;

    /// <summary>The secret parameter values this service uses, keyed by id. Kept in memory only.</summary>
    public IReadOnlyDictionary<string, SensitiveValue> SecretData => SecretKeys.SecretValues(SecretEnv.Values);

    /// <summary>Vault: KV mount.</summary>
    public string VaultMount { get; set; } = "secret";

    /// <summary>Vault: path of this service's entry under the mount.</summary>
    public string? VaultPath { get; set; }

    /// <summary>Vault: API path used in templates and policies, e.g. <c>secret/data/deployify/shop/api</c>.</summary>
    public string? VaultKvApiPath => VaultPath is null ? null : VaultClient.KvApiPath(VaultMount, VaultPath);

    /// <summary>
    /// Vault: where a canary or preview reads its secrets (<c>{path}/_candidate</c>), so the running pods' agents
    /// don't render the new values before promotion. The service's policy can read both.
    /// </summary>
    public string? VaultCandidatePath => VaultPath is null ? null : $"{VaultPath}/_candidate";

    /// <summary>Vault: the API path of <see cref="VaultCandidatePath"/>.</summary>
    public string? VaultCandidateKvApiPath => VaultCandidatePath is null ? null : VaultClient.KvApiPath(VaultMount, VaultCandidatePath);

    /// <summary>Vault: name of the Kubernetes auth role and the policy.</summary>
    public string? VaultRole { get; set; }

    /// <summary>Vault: file the agent renders under /vault/secrets.</summary>
    public string VaultSecretsFileName { get; set; } = "appsettings.secrets.json";

    /// <summary>Vault: extra agent annotations from secrets.vault.agentAnnotations.</summary>
    public Dictionary<string, string> VaultAgentAnnotations { get; set; } = [];
    public bool HasService => Ports.Count > 0;
    public bool HasIngress { get; set; }
    /// <summary>The host Deployify makes up from the service's name; null when the service has hosts of its own.</summary>
    public string? IngressHost { get; set; }

    /// <summary>Every host, and the path on it, that leads to the service from outside. Empty for a Route whose host OpenShift assigns.</summary>
    public IReadOnlyList<KubernetesHost> Hosts { get; set; } = [];

    /// <summary>The Gateway the service's HTTPRoutes attach to, or null when it has none (an Ingress, a Route, or not exposed).</summary>
    public KubernetesGatewayConfig? Gateway { get; set; }
    public string IngressClassName { get; set; } = "nginx";

    /// <summary>The Ingress's annotations: ingressAnnotations, plus cert-manager's with ingressTls.clusterIssuer.</summary>
    public Dictionary<string, string> IngressAnnotations { get; set; } = [];

    /// <summary>The Secret holding the Ingress host's certificate, or null for plain HTTP.</summary>
    public string? IngressTlsSecretName { get; set; }

    // ── OpenShift ─────────────────────────────────────────────────────────────
    /// <summary>An OpenShift Route is generated for the external HTTP binding (instead of an Ingress).</summary>
    public bool HasRoute { get; set; }

    /// <summary>The Route's host, or null to let OpenShift assign one.</summary>
    public string? RouteHost { get; set; }

    /// <summary>edge, passthrough, reencrypt or none.</summary>
    public string RouteTermination { get; set; } = "edge";

    /// <summary>Redirect, Allow or None.</summary>
    public string RouteInsecurePolicy { get; set; } = "Redirect";

    /// <summary>routes.canaryWeights: a canary's share is set by the Route's weights rather than its pods.</summary>
    public bool RouteCanaryWeights { get; set; }

    /// <summary>
    /// The port the Route sends requests to: the https binding's with passthrough and reencrypt,
    /// which send TLS on to the pod; null for the public HTTP port.
    /// </summary>
    public string? RouteTargetPort { get; set; }

    /// <summary>
    /// reencrypt: OpenShift's service CA issues the Service a certificate, which the pod mounts at
    /// <see cref="KubernetesManifestGenerator.ServingCertificatePath"/> and a project serves HTTPS
    /// with. The router trusts that CA without being told.
    /// </summary>
    public bool UsesServingCertificate { get; set; }

    /// <summary>Pods carry the restricted Pod Security Standard's security context.</summary>
    public bool RestrictedPodSecurity { get; set; }

    /// <summary>
    /// Restricted pods on the OpenShift target: the restricted-v2 SCC gives every container, injected
    /// ones included, a UID from the project's range, and refuses any other. So an injected container
    /// must not ask for a fixed UID (the Vault agent's 100, by default).
    /// </summary>
    public bool SccAssignsUser { get; set; }

    /// <summary>
    /// Restricted pods whose container listens below port 1024: the lowest such port, which the pod's
    /// <c>net.ipv4.ip_unprivileged_port_start</c> sysctl lowers the privileged range to. A non-root
    /// process can't bind a port below it, and a capability doesn't help (it's dropped at exec).
    /// </summary>
    public int? UnprivilegedPortStart { get; set; }
    // ── Command and volumes ───────────────────────────────────────────────────
    /// <summary>The AppHost's entrypoint (<c>WithEntrypoint</c>), or null for the image's.</summary>
    public List<string>? Command { get; set; }

    /// <summary>
    /// The AppHost's args (<c>WithArgs</c>), or null for the image's, as the manifest writes them:
    /// every <c>$</c> doubled, and an argument holding a secret as <c>$(NAME)</c> of the env var that
    /// holds it (see <see cref="KubernetesManifestGenerator.SecretArgVariable"/>).
    /// </summary>
    public List<string>? Args { get; set; }

    /// <summary>The AppHost's volumes, each a PersistentVolumeClaim in the service's namespace.</summary>
    public List<KubernetesVolume> Volumes { get; set; } = [];

    /// <summary>
    /// A volume the service writes to. Its pods then run one at a time (one replica, Recreate):
    /// a ReadWriteOnce claim is mounted on one node, and two copies of a database must not share its files.
    /// </summary>
    public bool HasWritableVolume => Volumes.Any(v => !v.ReadOnly);

    /// <summary>Secrets the pod lists in <c>imagePullSecrets</c>.</summary>
    public List<string> ImagePullSecrets { get; set; } = [];

    /// <summary>
    /// Registry login Deployify keeps as a Secret in this service's namespace, or null. The values
    /// may still be <c>env:</c> references; they are resolved when the Secret is applied.
    /// </summary>
    public RegistryPullSecret? RegistrySecret { get; set; }

    /// <summary>Paths of all generated YAML files for this service.</summary>
    public List<string> GeneratedFiles { get; set; } = [];

    // ── Dapr ──────────────────────────────────────────────────────────────────
    public bool DaprEnabled { get; set; }
    public string? DaprAppId { get; set; }
    public int? DaprAppPort { get; set; }
    /// <summary>The protocol the sidecar speaks to the app; null for HTTP, Dapr's default. See <see cref="Deployify.Core.Models.DaprEndpoint"/>.</summary>
    public string? DaprAppProtocol { get; set; }
    public int DaprHttpPort { get; set; } = 3500;
    public int DaprGrpcPort { get; set; } = 50001;

    // ── Health probes ─────────────────────────────────────────────────────────
    /// <summary>"tcp" (default), "http" or "none". See KubernetesTargetConfig.HealthCheckType.</summary>
    public string HealthCheckType { get; set; } = "tcp";

    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>Liveness path; null means liveness checks the port only. See KubernetesTargetConfig.HealthCheckLivenessPath.</summary>
    public string? HealthCheckLivenessPath { get; set; }

    /// <summary>The AppHost's probes, at most one of each type. They replace the ones above, unless the type is "none".</summary>
    public List<KubernetesProbe> Probes { get; set; } = [];
}

/// <summary>A volume of a service: the claim Deployify creates for it and where the container sees it.</summary>
/// <param name="Name">The volume's name in the AppHost (or <c>{service}-volume-{n}</c> for an unnamed one).</param>
/// <param name="ClaimName">The PersistentVolumeClaim, and the pod's volume: a DNS label made from <paramref name="Name"/>.</param>
/// <param name="MountPath">Where the container sees it.</param>
/// <param name="ReadOnly">Mounted read-only.</param>
/// <param name="Size">The storage the claim requests.</param>
/// <param name="StorageClassName">The claim's storage class, or null for the cluster's default.</param>
public sealed record KubernetesVolume(
    string Name, string ClaimName, string MountPath, bool ReadOnly, string Size, string? StorageClassName);

/// <summary>A docker-registry Secret Deployify maintains: its name, the registry, and the configured login.</summary>
public sealed record RegistryPullSecret(string Name, string Server, string? Username, string? Password);

public sealed class KubernetesPort
{
    public string Name { get; set; } = string.Empty;
    public int ContainerPort { get; set; }
    public string Protocol { get; set; } = "TCP";

    /// <summary>The binding is external (<c>WithExternalHttpEndpoints</c>).</summary>
    public bool IsExternal { get; set; }

    /// <summary>The binding's scheme (<c>http</c>, <c>https</c>, <c>tcp</c>…), or null when it has none.</summary>
    public string? Scheme { get; set; }

    /// <summary>
    /// True when the port serves HTTP. Set from the Aspire binding's scheme; when not set
    /// explicitly, falls back to guessing from the port name and number.
    /// </summary>
    public bool IsHttp
    {
        get => _isHttp ?? (Name.Contains("http", StringComparison.OrdinalIgnoreCase)
                           || ContainerPort is 80 or 443 or 8080 or 8443);
        set => _isHttp = value;
    }

    private bool? _isHttp;
}
