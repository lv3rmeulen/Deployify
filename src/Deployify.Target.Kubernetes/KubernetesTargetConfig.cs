using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Kubernetes-specific settings stored under targetConfig["kubernetes"]
/// in deployify-state.json.
/// </summary>
public sealed class KubernetesTargetConfig
{
    /// <summary>Path to kubeconfig file. Null = use default (~/.kube/config).</summary>
    public string? KubeConfigPath { get; set; }

    /// <summary>Kubernetes context to use. Null = current context.</summary>
    public string? Context { get; set; }

    /// <summary>
    /// Namespace prefix. Each service gets its own namespace: {NamespacePrefix}-{serviceName}.
    /// E.g. prefix "myapp" → namespace "myapp-api", "myapp-worker".
    /// </summary>
    public string NamespacePrefix { get; set; } = "deployify";

    /// <summary>
    /// Deploy every service into this one namespace (an OpenShift project) instead of a namespace of
    /// its own. The namespace must exist: Deployify never creates, labels or deletes it, so the account
    /// only needs rights inside it (OpenShift's <c>admin</c> role on the project), not cluster-wide
    /// rights to namespaces. Generated parameter values (the KubernetesSecret backend) are kept there
    /// too. One environment per namespace: a ConfigMap, <c>deployify-environment</c>, records which one
    /// deploys there, and another is refused. Null (the default) gives each service
    /// <c>{NamespacePrefix}-{service}</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }

    /// <summary>True when every service goes into <see cref="Namespace"/>.</summary>
    [JsonIgnore]
    public bool SharedNamespace => !string.IsNullOrWhiteSpace(Namespace);

    /// <summary>
    /// The environment's name (<c>EnvironmentConfig.Name</c>), filled in when the section is read; what
    /// the <see cref="Namespace"/> is claimed for. Not stored.
    /// </summary>
    [JsonIgnore]
    public string? EnvironmentName { get; set; }

    /// <summary>Whether to generate an Ingress resource for services with HTTP bindings.</summary>
    public bool GenerateIngress { get; set; } = true;

    /// <summary>Ingress class name (e.g. nginx, traefik).</summary>
    public string IngressClassName { get; set; } = "nginx";

    /// <summary>Base domain for auto-generated Ingress hosts. E.g. "example.com" → host "api.example.com".</summary>
    public string? IngressBaseDomain { get; set; }

    /// <summary>
    /// Added to the service name in every Ingress, HTTPRoute and Route host: <c>{service}{suffix}.{domain}</c>, and to the
    /// hosts a service has of its own (<see cref="KubernetesServiceSettings.Hosts"/>).
    /// An environment added with <c>env add --extends</c> gets <c>-{environment}</c> (<c>api-pr-42.example.com</c>),
    /// so it doesn't claim its base's hosts, and the base's <c>*.{domain}</c> wildcard DNS and
    /// certificate still cover it. Lowercase letters, digits and '-', starting with '-'.
    /// </summary>
    public string? IngressHostSuffix { get; set; }

    /// <summary>
    /// HTTPS for the Ingresses: a cert-manager ClusterIssuer to get each host a certificate from, and/or
    /// the Secret holding the certificate. Null serves plain HTTP.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KubernetesIngressTlsConfig? IngressTls { get; set; }

    /// <summary>
    /// Annotations every Ingress gets, for what the ingress controller reads there, such as
    /// <c>nginx.ingress.kubernetes.io/proxy-body-size</c> or <c>traefik.ingress.kubernetes.io/router.middlewares</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? IngressAnnotations { get; set; }

    /// <summary>
    /// Expose external HTTP bindings through the Gateway API: an HTTPRoute for each service, attached to a Gateway that
    /// already exists, instead of an Ingress. Null (the default) generates Ingresses.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KubernetesGatewayConfig? Gateway { get; set; }

    /// <summary>Default CPU request for all containers.</summary>
    public string CpuRequest { get; set; } = "100m";

    /// <summary>Default CPU limit for all containers.</summary>
    public string CpuLimit { get; set; } = "500m";

    /// <summary>Default memory request for all containers.</summary>
    public string MemoryRequest { get; set; } = "128Mi";

    /// <summary>Default memory limit for all containers.</summary>
    public string MemoryLimit { get; set; } = "512Mi";

    /// <summary>Default number of replicas per service.</summary>
    public int DefaultReplicas { get; set; } = 1;

    /// <summary>
    /// Liveness/readiness probe type: "tcp" (default) checks the port is open, "http" calls
    /// <see cref="HealthCheckPath"/>, "none" adds no probes. A probe of the AppHost
    /// (<c>WithHttpProbe</c>) replaces the one of its type, except with "none". TCP is the default because
    /// Aspire's ServiceDefaults only map /health in the Development environment, so an
    /// HTTP probe would restart a Production pod in a loop.
    /// Any other value is an error.
    /// </summary>
    public string HealthCheckType { get; set; } = "tcp";

    /// <summary>HTTP path of the readiness probe when <see cref="HealthCheckType"/> is "http".</summary>
    public string HealthCheckPath { get; set; } = "/health";

    /// <summary>
    /// HTTP path of the liveness probe when <see cref="HealthCheckType"/> is "http", such as "/alive"
    /// for Aspire's ServiceDefaults, which only run the checks tagged "live" there. Unset (the default),
    /// liveness only checks that the port is open: <see cref="HealthCheckPath"/> usually covers the
    /// app's dependencies too, and a failing liveness probe restarts the pod, which can't bring back a
    /// database that is down but restarts every replica while it is.
    /// </summary>
    public string? HealthCheckLivenessPath { get; set; }

    /// <summary>Base port for services whose Aspire bindings carry no port.</summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>
    /// Existing image pull Secrets (type <c>kubernetes.io/dockerconfigjson</c>) that every pod lists
    /// in <c>imagePullSecrets</c>. Each one must exist in every service namespace; to have
    /// Deployify create it there, use <see cref="RegistryCredentials"/> instead.
    /// </summary>
    public List<string> ImagePullSecrets { get; set; } = [];

    /// <summary>
    /// Credentials for a private registry. Deployify keeps them as a docker-registry Secret in every
    /// service namespace (applied from memory, never written to the output folder) and adds it to
    /// the pods' <c>imagePullSecrets</c>.
    /// </summary>
    public RegistryCredentialsConfig? RegistryCredentials { get; set; }

    /// <summary>
    /// Expose external HTTP bindings as OpenShift Routes instead of Ingresses. Null (the default)
    /// generates Ingresses. The OpenShift target reads it too, or <c>openshift.routes</c>, whichever is set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public KubernetesRouteConfig? Routes { get; set; }

    /// <summary>
    /// Give every pod the security context of the "restricted" Pod Security Standard: non-root,
    /// no privilege escalation, every capability dropped and the RuntimeDefault seccomp profile,
    /// with no fixed user ID, so OpenShift's restricted-v2 SCC admits it unchanged. Null or false
    /// leaves the security context to the cluster. The OpenShift target turns it on, unless this or
    /// <c>openshift.restrictedPodSecurity</c> says false.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RestrictedPodSecurity { get; set; }

    /// <summary>
    /// The environment deploys with the OpenShift target, so restricted pods run under the restricted-v2
    /// SCC, which gives each container a UID from the project's range and the restricted security
    /// context's other fields. Not a setting: it follows from the environment's target.
    /// </summary>
    [JsonIgnore]
    public bool OnOpenShift { get; set; }

    /// <summary>
    /// Storage each volume's PersistentVolumeClaim requests, unless <see cref="Volumes"/> gives it its own.
    /// Null means 1Gi. A claim can grow later if its storage class allows it, never shrink.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultVolumeSize { get; set; }

    /// <summary>Storage class of the volumes' claims. Null uses the cluster's default class.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageClassName { get; set; }

    /// <summary>
    /// Settings for single volumes, keyed by the volume's name in the AppHost (as <c>deployify explain</c>
    /// shows it): <c>{ "pg-data": { "size": "20Gi" } }</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, KubernetesVolumeConfig>? Volumes { get; set; }

    /// <summary>The size a volume's claim requests.</summary>
    internal string VolumeSize(string volume)
        => Volumes?.GetValueOrDefault(volume)?.Size is { Length: > 0 } size ? size
            : string.IsNullOrWhiteSpace(DefaultVolumeSize) ? "1Gi" : DefaultVolumeSize.Trim();

    /// <summary>The storage class of a volume's claim, or null for the cluster's default.</summary>
    internal string? VolumeStorageClass(string volume)
        => Volumes?.GetValueOrDefault(volume)?.StorageClassName is { Length: > 0 } storageClass ? storageClass
            : string.IsNullOrWhiteSpace(StorageClassName) ? null : StorageClassName.Trim();

    /// <summary>
    /// Settings for single services, keyed by their Aspire resource name, such as
    /// <c>"services": { "api": { "memoryLimit": "2Gi" } }</c>. They win over what the AppHost sets with
    /// <c>WithDeployifyKubernetes</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, KubernetesServiceSettings>? Services { get; set; }
}

/// <summary>The Gateway the services' HTTPRoutes attach to, under targetConfig["kubernetes"].gateway.</summary>
public sealed class KubernetesGatewayConfig
{
    /// <summary>The Gateway's name. It must already exist; Deployify never creates or changes it.</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The Gateway's namespace. Its listeners must allow routes from the services' namespaces
    /// (<c>allowedRoutes.namespaces</c>). Null: the namespace of each service.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>The listener to attach to, such as one for HTTPS only. Null: every listener that takes the host.</summary>
    public string? SectionName { get; set; }

    /// <summary>
    /// Whether the Gateway serves HTTPS, which only it knows. It decides the addresses Deployify shows, nothing in the route.
    /// </summary>
    public bool Https { get; set; } = true;

    /// <summary><c>{namespace}/{name}</c>, for a service in <paramref name="serviceNamespace"/>.</summary>
    internal string In(string serviceNamespace)
        => $"{(string.IsNullOrWhiteSpace(Namespace) ? serviceNamespace : Namespace.Trim())}/{Name.Trim()}";
}

/// <summary>HTTPS settings for the Ingresses, under targetConfig["kubernetes"].ingressTls.</summary>
public sealed class KubernetesIngressTlsConfig
{
    /// <summary>
    /// A cert-manager ClusterIssuer (such as <c>letsencrypt-prod</c>): cert-manager then gets each Ingress's host
    /// a certificate and keeps it in <see cref="SecretName"/>, by default <c>{service}-tls</c>. A ClusterIssuer,
    /// not an Issuer, since every service has a namespace of its own.
    /// </summary>
    public string? ClusterIssuer { get; set; }

    /// <summary>
    /// The Secret (type <c>kubernetes.io/tls</c>) holding the certificate. Without <see cref="ClusterIssuer"/>, it must
    /// already exist in every service namespace, such as a copy of a wildcard certificate.
    /// </summary>
    public string? SecretName { get; set; }
}

/// <summary>One volume's settings, under targetConfig["kubernetes"].volumes.</summary>
public sealed class KubernetesVolumeConfig
{
    /// <summary>Storage the claim requests, e.g. <c>20Gi</c>.</summary>
    public string? Size { get; set; }

    /// <summary>The claim's storage class.</summary>
    public string? StorageClassName { get; set; }
}

/// <summary>OpenShift Route settings, under targetConfig["kubernetes"].routes or targetConfig["openshift"].routes.</summary>
public sealed class KubernetesRouteConfig
{
    /// <summary>Generate a Route for every service with an external HTTP binding.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Base domain for Route hosts: <c>example.com</c> gives <c>api.example.com</c>. Null leaves the
    /// host to OpenShift, which assigns <c>{service}-{namespace}.{cluster apps domain}</c>. When null,
    /// kubernetes.ingressBaseDomain is used if it is set.
    /// </summary>
    public string? BaseDomain { get; set; }

    /// <summary>
    /// TLS termination: <c>edge</c> (default: the router terminates TLS with its own certificate, and
    /// the Route goes to the plain-HTTP endpoint), <c>reencrypt</c> (the router re-encrypts to the
    /// service's https endpoint, which serves the certificate OpenShift's service CA issues the
    /// Service), <c>passthrough</c> (TLS goes to the https endpoint of a container that brings its own
    /// certificate), or <c>none</c> for plain HTTP.
    /// </summary>
    public string Termination { get; set; } = "edge";

    /// <summary>
    /// What the router does with plain HTTP when TLS is on: <c>Redirect</c> (default), <c>Allow</c>
    /// or <c>None</c>. Not used with <c>none</c> termination.
    /// </summary>
    public string InsecureEdgeTerminationPolicy { get; set; } = "Redirect";

    /// <summary>
    /// A canary of a service with a Route gets exactly each step's weight of the Route's traffic: the
    /// Route splits it between the service's Service and a Service of the canary's own
    /// (<c>alternateBackends</c>). The canary's pods are then out of the service's Service, so requests
    /// from inside the cluster only reach the running version until promotion. False (the default)
    /// keeps the canary in the service's Service, where its share follows from the number of pods,
    /// for every caller. Not for <c>reencrypt</c> Routes, whose canary would need a certificate of its own.
    /// </summary>
    public bool CanaryWeights { get; set; }

    /// <summary>
    /// Settings for one service's Route, keyed by service name, such as
    /// <c>"services": { "web": { "termination": "passthrough" } }</c>. What a service leaves unset,
    /// and every service not listed, takes the settings above.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, KubernetesServiceRouteConfig>? Services { get; set; }

    /// <summary>The settings for <paramref name="service"/>'s Route, its name matched in any case, or null.</summary>
    internal KubernetesServiceRouteConfig? For(string service)
        => Services?.FirstOrDefault(s => string.Equals(s.Key, service, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>One service's Route settings, under routes.services; unset ones take the routes settings.</summary>
public sealed class KubernetesServiceRouteConfig
{
    /// <summary><c>edge</c>, <c>reencrypt</c>, <c>passthrough</c> or <c>none</c>, for this service only.</summary>
    public string? Termination { get; set; }

    /// <summary><c>Redirect</c>, <c>Allow</c> or <c>None</c>, for this service only.</summary>
    public string? InsecureEdgeTerminationPolicy { get; set; }
}

/// <summary>A private registry's login, stored under targetConfig["kubernetes"].registryCredentials.</summary>
public sealed class RegistryCredentialsConfig
{
    /// <summary>Registry host, e.g. <c>abc123.gra7.container-registry.ovh.net</c>. Default: the host of containerRegistry.</summary>
    public string? Server { get; set; }

    /// <summary>User name. May be an <c>"env:NAME"</c> reference.</summary>
    public string? Username { get; set; }

    /// <summary>Password or access token. Prefer <c>"env:NAME"</c> so it stays out of the state file.</summary>
    public string? Password { get; set; }

    /// <summary>Name of the Secret created in each service namespace.</summary>
    public string SecretName { get; set; } = "deployify-registry";
}
