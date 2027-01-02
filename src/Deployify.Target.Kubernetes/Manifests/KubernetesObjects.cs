using System.Collections.Generic;
using Deployify.Yaml;
using YamlDotNet.Serialization;

namespace Deployify.Target.Kubernetes.Manifests;

// The subset of the Kubernetes API that Deployify writes. Property order is the order in the
// YAML. Names and other identifiers Deployify derives are plain strings; anything that comes
// from the user or the app is Quoted. Optional parts are null (or empty) and left out.

internal sealed class ObjectMeta
{
    public required string Name { get; init; }
    public string? Namespace { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public Dictionary<string, Quoted>? Annotations { get; init; }
}

internal sealed class NamespaceManifest
{
    public string ApiVersion => "v1";
    public string Kind => "Namespace";
    public required ObjectMeta Metadata { get; init; }
}

internal sealed class ConfigMapManifest
{
    public string ApiVersion => "v1";
    public string Kind => "ConfigMap";
    public required ObjectMeta Metadata { get; init; }
    public required Dictionary<string, Quoted> Data { get; init; }
}

internal sealed class SecretManifest
{
    public string ApiVersion => "v1";
    public string Kind => "Secret";
    public required ObjectMeta Metadata { get; init; }
    public string Type => "Opaque";
    /// <summary>
    /// Base64, not <c>stringData</c>: stringData is write-only, so a client-side apply or a Helm upgrade
    /// that drops a key there leaves it in the live <c>data</c>.
    /// </summary>
    public required Dictionary<string, string> Data { get; init; }
}

internal sealed class ServiceAccountManifest
{
    public string ApiVersion => "v1";
    public string Kind => "ServiceAccount";
    public required ObjectMeta Metadata { get; init; }
}

// ── Deployment ────────────────────────────────────────────────────────────────

internal sealed class DeploymentManifest
{
    public string ApiVersion => "apps/v1";
    public string Kind => "Deployment";
    public required ObjectMeta Metadata { get; init; }
    public required DeploymentSpec Spec { get; init; }

    /// <summary>The service's own settings, laid over this object when it is written: the AppHost's, then the environment's.</summary>
    [YamlIgnore]
    public IReadOnlyList<KubernetesServiceSettings> Settings { get; init; } = [];
}

internal sealed class DeploymentSpec
{
    /// <summary>Left out for an autoscaled service: applying the Deployment then leaves its number of pods as it is.</summary>
    public int? Replicas { get; init; }
    /// <summary>Recreate for a service with a writable volume: see KubernetesManifestBuilder.</summary>
    public DeploymentStrategy? Strategy { get; init; }
    public required LabelSelector Selector { get; init; }
    public required PodTemplate Template { get; init; }
}

/// <summary>Scales a Deployment by the average load of its pods.</summary>
internal sealed class HorizontalPodAutoscalerManifest
{
    public string ApiVersion => "autoscaling/v2";
    public string Kind => "HorizontalPodAutoscaler";
    public required ObjectMeta Metadata { get; init; }
    public required HorizontalPodAutoscalerSpec Spec { get; init; }
}

internal sealed class HorizontalPodAutoscalerSpec
{
    public required ScaleTargetReference ScaleTargetRef { get; init; }
    public required int MinReplicas { get; init; }
    public required int MaxReplicas { get; init; }
    public required List<MetricSpec> Metrics { get; init; }
}

internal sealed class ScaleTargetReference
{
    public string ApiVersion => "apps/v1";
    public string Kind => "Deployment";
    public required string Name { get; init; }
}

internal sealed class MetricSpec
{
    public required string Type { get; init; }
    public ResourceMetric? Resource { get; init; }
    public ResourceMetric? ContainerResource { get; init; }
}

internal sealed class ResourceMetric
{
    public required string Name { get; init; }

    /// <summary>For a <c>containerResource</c>: the one container that counts.</summary>
    public string? Container { get; init; }
    public required MetricTarget Target { get; init; }
}

internal sealed class MetricTarget
{
    public string Type => "Utilization";
    public required int AverageUtilization { get; init; }
}

internal sealed class DeploymentStrategy
{
    public required string Type { get; init; }
}

// ── Job (run-once) ─────────────────────────────────────────────────────────────

internal sealed class JobManifest
{
    public string ApiVersion => "batch/v1";
    public string Kind => "Job";
    public required ObjectMeta Metadata { get; init; }
    public required JobSpec Spec { get; init; }

    /// <summary>As for <see cref="DeploymentManifest.Settings"/>.</summary>
    [YamlIgnore]
    public IReadOnlyList<KubernetesServiceSettings> Settings { get; init; } = [];
}

internal sealed class JobSpec
{
    /// <summary>No retries: a failed migration fails the apply rather than running again on its own.</summary>
    public int BackoffLimit => 0;
    public required long ActiveDeadlineSeconds { get; init; }
    public required int TtlSecondsAfterFinished { get; init; }
    public required PodTemplate Template { get; init; }
}

internal sealed class LabelSelector
{
    public required Dictionary<string, string> MatchLabels { get; init; }
}

internal sealed class PodTemplate
{
    public required PodTemplateMeta Metadata { get; init; }
    public required PodSpec Spec { get; init; }
}

internal sealed class PodTemplateMeta
{
    public required Dictionary<string, string> Labels { get; init; }
    public Dictionary<string, Quoted>? Annotations { get; init; }
}

internal sealed class PodSpec
{
    public string? ServiceAccountName { get; init; }
    public string? RestartPolicy { get; init; }
    public List<PullSecretReference>? ImagePullSecrets { get; init; }
    public required List<Container> Containers { get; init; }
    public List<Volume>? Volumes { get; init; }
    public PodSecurityContext? SecurityContext { get; init; }
}

internal sealed class PodSecurityContext
{
    public required bool RunAsNonRoot { get; init; }
    public required SeccompProfile SeccompProfile { get; init; }
    public List<Sysctl>? Sysctls { get; init; }
}

internal sealed class Sysctl
{
    public required string Name { get; init; }
    public required Quoted Value { get; init; }
}

internal sealed class SeccompProfile
{
    public required string Type { get; init; }
}

internal sealed class ContainerSecurityContext
{
    public required bool AllowPrivilegeEscalation { get; init; }
    public required Capabilities Capabilities { get; init; }
}

internal sealed class Capabilities
{
    public required List<string> Drop { get; init; }
}

internal sealed class PullSecretReference
{
    public required Quoted Name { get; init; }
}

internal sealed class Container
{
    public required string Name { get; init; }
    public required Quoted Image { get; init; }
    public string ImagePullPolicy => "Always";
    /// <summary>The AppHost's entrypoint, in place of the image's ENTRYPOINT.</summary>
    public List<Quoted>? Command { get; init; }

    /// <summary>The AppHost's args, in place of the image's CMD. <c>$(NAME)</c> is an env var; <c>$$</c> a literal <c>$</c>.</summary>
    public List<Quoted>? Args { get; init; }
    public List<NamedContainerPort>? Ports { get; init; }
    public List<EnvFromSource>? EnvFrom { get; init; }
    public List<EnvVar>? Env { get; init; }
    public required ResourceRequirements Resources { get; init; }
    public Probe? StartupProbe { get; init; }
    public Probe? LivenessProbe { get; init; }
    public Probe? ReadinessProbe { get; init; }
    public List<VolumeMount>? VolumeMounts { get; init; }
    public ContainerSecurityContext? SecurityContext { get; init; }
}

internal sealed class NamedContainerPort
{
    public required string Name { get; init; }
    public required int ContainerPort { get; init; }
    public required string Protocol { get; init; }
}

internal sealed class EnvFromSource
{
    public LocalObjectReference? ConfigMapRef { get; init; }
    public LocalObjectReference? SecretRef { get; init; }
}

internal sealed class LocalObjectReference
{
    public required string Name { get; init; }
}

internal sealed class EnvVar
{
    public required string Name { get; init; }
    public Quoted? Value { get; init; }
    public EnvVarSource? ValueFrom { get; init; }
}

internal sealed class EnvVarSource
{
    public required SecretKeySelector SecretKeyRef { get; init; }
}

internal sealed class SecretKeySelector
{
    public required string Name { get; init; }
    public required Quoted Key { get; init; }
}

internal sealed class ResourceRequirements
{
    public ResourceList? Requests { get; init; }
    public ResourceList? Limits { get; init; }
}

internal sealed class ResourceList
{
    public string? Cpu { get; init; }
    public string? Memory { get; init; }
}

internal sealed class Probe
{
    public HttpGetAction? HttpGet { get; init; }
    public TcpSocketAction? TcpSocket { get; init; }
    public int? InitialDelaySeconds { get; init; }
    public int? PeriodSeconds { get; init; }
    public int? TimeoutSeconds { get; init; }
    public int? FailureThreshold { get; init; }
    public int? SuccessThreshold { get; init; }
}

internal sealed class HttpGetAction
{
    public required Quoted Path { get; init; }
    public required string Port { get; init; }
    public string? Scheme { get; init; }
}

internal sealed class TcpSocketAction
{
    public required string Port { get; init; }
}

internal sealed class VolumeMount
{
    public required string Name { get; init; }
    public required string MountPath { get; init; }
    public bool? ReadOnly { get; init; }
}

internal sealed class Volume
{
    public required string Name { get; init; }
    public CsiVolumeSource? Csi { get; init; }
    public PersistentVolumeClaimVolumeSource? PersistentVolumeClaim { get; init; }
    public SecretVolumeSource? Secret { get; init; }
}

internal sealed class SecretVolumeSource
{
    public required string SecretName { get; init; }
}

internal sealed class PersistentVolumeClaimVolumeSource
{
    public required string ClaimName { get; init; }
    public bool? ReadOnly { get; init; }
}

internal sealed class CsiVolumeSource
{
    public required string Driver { get; init; }
    public bool ReadOnly { get; init; }
    public required Dictionary<string, string> VolumeAttributes { get; init; }
}

// ── Service, Ingress, PVC ─────────────────────────────────────────────────────

internal sealed class ServiceManifest
{
    public string ApiVersion => "v1";
    public string Kind => "Service";
    public required ObjectMeta Metadata { get; init; }
    public required ServiceSpec Spec { get; init; }
}

internal sealed class ServiceSpec
{
    public required Dictionary<string, string> Selector { get; init; }
    public required List<ServicePort> Ports { get; init; }
    public string Type => "ClusterIP";
}

internal sealed class ServicePort
{
    public required string Name { get; init; }
    public required int Port { get; init; }
    public required string TargetPort { get; init; }
    public required string Protocol { get; init; }
}

internal sealed class IngressManifest
{
    public string ApiVersion => "networking.k8s.io/v1";
    public string Kind => "Ingress";
    public required ObjectMeta Metadata { get; init; }
    public required IngressSpec Spec { get; init; }

    /// <summary>Whether its one host is the one Deployify makes up, which a Helm chart has in its values.</summary>
    [YamlIgnore]
    public bool HasGeneratedHost { get; init; }
}

internal sealed class IngressSpec
{
    public required string IngressClassName { get; init; }
    public List<IngressTls>? Tls { get; init; }
    public required List<IngressRule> Rules { get; init; }
}

internal sealed class IngressTls
{
    public required List<string> Hosts { get; init; }
    public required Quoted SecretName { get; init; }
}

internal sealed class IngressRule
{
    public required string Host { get; init; }
    public required HttpIngressRuleValue Http { get; init; }
}

internal sealed class HttpIngressRuleValue
{
    public required List<HttpIngressPath> Paths { get; init; }
}

internal sealed class HttpIngressPath
{
    public required string Path { get; init; }
    public required string PathType { get; init; }
    public required IngressBackend Backend { get; init; }
}

internal sealed class IngressBackend
{
    public required IngressServiceBackend Service { get; init; }
}

internal sealed class IngressServiceBackend
{
    public required string Name { get; init; }
    public required ServiceBackendPort Port { get; init; }
}

internal sealed class ServiceBackendPort
{
    public required string Name { get; init; }
}

/// <summary>A Gateway API HTTPRoute (gateway.networking.k8s.io/v1).</summary>
internal sealed class HttpRouteManifest
{
    public string ApiVersion => "gateway.networking.k8s.io/v1";
    public string Kind => "HTTPRoute";
    public required ObjectMeta Metadata { get; init; }
    public required HttpRouteSpec Spec { get; init; }
}

internal sealed class HttpRouteSpec
{
    public required List<HttpRouteParent> ParentRefs { get; init; }
    public required List<Quoted> Hostnames { get; init; }
    public required List<HttpRouteRule> Rules { get; init; }
}

internal sealed class HttpRouteParent
{
    public required Quoted Name { get; init; }
    public Quoted? Namespace { get; init; }
    public Quoted? SectionName { get; init; }
}

internal sealed class HttpRouteRule
{
    public required List<HttpRouteMatch> Matches { get; init; }
    public required List<HttpRouteBackend> BackendRefs { get; init; }
}

internal sealed class HttpRouteMatch
{
    public required HttpRoutePath Path { get; init; }
}

internal sealed class HttpRoutePath
{
    public string Type => "PathPrefix";
    public required Quoted Value { get; init; }
}

internal sealed class HttpRouteBackend
{
    public required string Name { get; init; }
    public required int Port { get; init; }
}

/// <summary>An OpenShift Route (route.openshift.io/v1).</summary>
internal sealed class RouteManifest
{
    public string ApiVersion => "route.openshift.io/v1";
    public string Kind => "Route";
    public required ObjectMeta Metadata { get; init; }
    public required RouteSpec Spec { get; init; }
}

internal sealed class RouteSpec
{
    /// <summary>Null lets OpenShift assign the host.</summary>
    public Quoted? Host { get; init; }

    /// <summary>Null for every path.</summary>
    public Quoted? Path { get; init; }
    public required RouteTargetReference To { get; init; }
    public required RoutePort Port { get; init; }
    public RouteTls? Tls { get; init; }
}

internal sealed class RouteTargetReference
{
    public string Kind => "Service";
    public required string Name { get; init; }
    public int Weight => 100;
}

internal sealed class RoutePort
{
    public required string TargetPort { get; init; }
}

internal sealed class RouteTls
{
    public required string Termination { get; init; }
    public string? InsecureEdgeTerminationPolicy { get; init; }
}

internal sealed class PersistentVolumeClaimManifest
{
    public string ApiVersion => "v1";
    public string Kind => "PersistentVolumeClaim";
    public required ObjectMeta Metadata { get; init; }
    public required PersistentVolumeClaimSpec Spec { get; init; }
}

internal sealed class PersistentVolumeClaimSpec
{
    public required List<string> AccessModes { get; init; }
    public string? StorageClassName { get; init; }
    public required StorageRequest Resources { get; init; }
}

internal sealed class StorageRequest
{
    public required Dictionary<string, string> Requests { get; init; }
}

// ── Secrets Store CSI driver ──────────────────────────────────────────────────

internal sealed class SecretProviderClassManifest
{
    public string ApiVersion => "secrets-store.csi.x-k8s.io/v1";
    public string Kind => "SecretProviderClass";
    public required ObjectMeta Metadata { get; init; }
    public required SecretProviderClassSpec Spec { get; init; }
}

internal sealed class SecretProviderClassSpec
{
    public required string Provider { get; init; }
    public required List<SecretObject> SecretObjects { get; init; }
    public required Dictionary<string, Quoted> Parameters { get; init; }
}

internal sealed class SecretObject
{
    public required string SecretName { get; init; }
    public string Type => "Opaque";
    public required Dictionary<string, string> Labels { get; init; }
    public required List<SecretObjectData> Data { get; init; }
}

internal sealed class SecretObjectData
{
    public required Quoted ObjectName { get; init; }
    public required Quoted Key { get; init; }
}
