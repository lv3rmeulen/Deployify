using Deployify.Target.Kubernetes;

namespace Deployify.Target.OpenShift;

/// <summary>
/// OpenShift settings stored under targetConfig["openshift"] in deployify-state.json. Namespaces,
/// resources, probes and registry settings come from targetConfig["kubernetes"], shared with the
/// Kubernetes target.
/// </summary>
/// <remarks>
/// Without <see cref="Server"/>, Deployify uses the kubeconfig <c>oc login</c> wrote
/// (kubernetes.kubeConfigPath and kubernetes.context, or the current context). With it, Deployify
/// logs in with <see cref="Token"/> itself, which suits CI: keep the token in OPENSHIFT_TOKEN.
/// </remarks>
public sealed class OpenShiftTargetConfig
{
    /// <summary>
    /// API server URL, e.g. <c>https://api.cluster.example.com:6443</c>. When unset, OPENSHIFT_SERVER
    /// is used, but only if kubernetes.kubeConfigPath and kubernetes.context are unset too; otherwise
    /// the kubeconfig is used as it is. Set this to <c>"env:OPENSHIFT_SERVER"</c> to log in with the
    /// variable whatever the kubernetes settings say.
    /// </summary>
    public string? Server { get; set; }

    /// <summary>
    /// Bearer token for <see cref="Server"/>: a service account token, or the one <c>oc whoami -t</c>
    /// prints. Prefer <c>"env:NAME"</c>; when unset, OPENSHIFT_TOKEN is used.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>PEM file of the CA that signed the API server's certificate. Null trusts the system's CAs.</summary>
    public string? CertificateAuthority { get; set; }

    /// <summary>Skip verifying the API server's certificate. For test clusters only.</summary>
    public bool InsecureSkipTlsVerify { get; set; }

    /// <summary>
    /// Where the kubeconfig for <see cref="Server"/> and <see cref="Token"/> is written. Default:
    /// <c>{LocalApplicationData}/deployify/openshift/{server}-{fingerprint}-{process}.kubeconfig</c>, one
    /// file per server, token and TLS settings and per run, deleted when the run ends. A path set here
    /// is never deleted, so it keeps the token, and must be the environment's own: two environments
    /// with different tokens can't share one.
    /// </summary>
    public string? KubeconfigPath { get; set; }

    /// <summary>
    /// Expose external HTTP bindings as Routes (on by default). Off, kubernetes.generateIngress and
    /// ingressBaseDomain apply as on the Kubernetes target, and OpenShift turns each Ingress into a Route.
    /// Unset here, kubernetes.routes is used if it is set; set in both, the two must agree.
    /// </summary>
    public KubernetesRouteConfig Routes { get; set; } = new();

    /// <summary>
    /// Give pods the restricted security context OpenShift's default restricted-v2 SCC admits
    /// (on by default). Turn it off only when the service account may use another SCC.
    /// Unset here, kubernetes.restrictedPodSecurity is used if it is set; set in both, the two must agree.
    /// </summary>
    public bool RestrictedPodSecurity { get; set; } = true;
}
