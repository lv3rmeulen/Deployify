using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// The <c>autoscaling</c> setting of one service: how many pods a HorizontalPodAutoscaler runs, and the load it aims for.
/// </summary>
public sealed class KubernetesAutoscaling
{
    /// <summary>The CPU target when no target is set, in percent: what Kubernetes itself uses.</summary>
    internal const int DefaultCpuUtilization = 80;

    /// <summary>False turns autoscaling off, for an environment that shouldn't scale as the AppHost says.</summary>
    public bool? Enabled { get; set; }

    /// <summary>The least pods. Defaults to the service's replicas: <c>WithReplicas</c>, or the target's <c>defaultReplicas</c>.</summary>
    public int? MinReplicas { get; set; }

    /// <summary>The most pods. Autoscaling can't do without it.</summary>
    public int? MaxReplicas { get; set; }

    /// <summary>
    /// The average CPU to aim for, in percent of the container's <c>cpuRequest</c>. 80 when neither this nor
    /// <see cref="MemoryUtilization"/> is set. 0 doesn't look at CPU.
    /// </summary>
    public int? CpuUtilization { get; set; }

    /// <summary>The average memory to aim for, in percent of the container's <c>memoryRequest</c>. 0 doesn't look at memory.</summary>
    public int? MemoryUtilization { get; set; }

    internal KubernetesAutoscaling Copy() => (KubernetesAutoscaling)MemberwiseClone();

    /// <summary>
    /// What the AppHost and the environment make together of <paramref name="svc"/>'s autoscaling, or null for a fixed number of
    /// pods. Call it once the service's CPU and memory are known. <paramref name="count"/> is the fixed number the environment
    /// gives the service, which wins over autoscaling from the AppHost.
    /// </summary>
    internal static KubernetesAutoscaler? Resolve(
        KubernetesServiceManifest svc, KubernetesAutoscaling? appHost, KubernetesAutoscaling? environment, int? count)
    {
        if ((environment?.Enabled ?? appHost?.Enabled ?? (environment is not null || appHost is not null)) is false)
        {
            return null;
        }

        if (count is not null)
        {
            return environment is null
                ? null
                : throw Problem($"have autoscaling and a count of {Text(count.Value)} in serviceOverrides.{svc.ServiceName}. Remove one of them.");
        }

        int? min = null, max = null, cpu = null, memory = null;
        foreach (var layer in new[] { appHost, environment }.OfType<KubernetesAutoscaling>())
        {
            if (layer.MinReplicas < 1 || layer.MaxReplicas < 1)
            {
                throw Problem("ask for autoscaling to less than 1 pod, which a cluster doesn't do by CPU or memory.");
            }

            if (layer.CpuUtilization < 0 || layer.MemoryUtilization < 0)
            {
                throw Problem("have an autoscaling target below 0 percent.");
            }

            if (layer.MinReplicas > layer.MaxReplicas)
            {
                throw Problem($"ask for at least {Text(layer.MinReplicas!.Value)} pods, but at most {Text(layer.MaxReplicas!.Value)}.");
            }

            (min, max) = (layer.MinReplicas ?? min, layer.MaxReplicas ?? max);
            if (min > max)
            {
                // Only one of the two is this layer's: the other, from a lower level, follows.
                (min, max) = layer.MaxReplicas is not null ? (max, max) : (min, min);
            }

            (cpu, memory) = (layer.CpuUtilization ?? cpu, layer.MemoryUtilization ?? memory);
        }

        if (max is not { } most)
        {
            throw Problem("have autoscaling without maxReplicas, the most pods it may run.");
        }

        if (svc.HasWritableVolume)
        {
            throw Problem($"have autoscaling, but the service has a volume ({string.Join(", ", svc.Volumes.Where(v => !v.ReadOnly).Select(v => v.Name))}), " +
                          "which only one pod can use.");
        }

        if (cpu is null && memory is null)
        {
            cpu = DefaultCpuUtilization;
        }

        if ((cpu ?? 0) == 0 && (memory ?? 0) == 0)
        {
            throw Problem("have autoscaling with neither a cpuUtilization nor a memoryUtilization to go by.");
        }

        CheckRequest(cpu, "cpuUtilization", "cpuRequest", svc.CpuRequest);
        CheckRequest(memory, "memoryUtilization", "memoryRequest", svc.MemoryRequest);

        return new KubernetesAutoscaler(min ?? Math.Clamp(svc.Replicas, 1, most), most, cpu is > 0 ? cpu : null, memory is > 0 ? memory : null);

        void CheckRequest(int? target, string targetSetting, string requestSetting, string request)
        {
            if (target > 0 && (KubernetesServiceSettings.Quantity(request) ?? 0) == 0)
            {
                throw Problem($"have a {targetSetting}, which is a share of the {requestSetting}, but the service has none.");
            }
        }

        InvalidOperationException Problem(string problem) => KubernetesServiceSettings.Invalid(svc.ServiceName, problem);
    }

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);
}

/// <summary>A service's autoscaler: the least and most pods, and the CPU and memory targets in percent (null for none).</summary>
public sealed record KubernetesAutoscaler(int MinReplicas, int MaxReplicas, int? CpuUtilization, int? MemoryUtilization)
{
    /// <summary>The object's kind as kubectl takes it.</summary>
    internal const string Resource = "horizontalpodautoscalers";

    /// <summary>The file it is written to.</summary>
    internal const string FileName = "hpa.yaml";

    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration";

    public override string ToString()
    {
        var targets = new[]
        {
            CpuUtilization is { } cpu ? string.Create(CultureInfo.InvariantCulture, $"{cpu}% cpu") : null,
            MemoryUtilization is { } memory ? string.Create(CultureInfo.InvariantCulture, $"{memory}% memory") : null
        };
        return string.Create(CultureInfo.InvariantCulture, $"{MinReplicas}-{MaxReplicas} pods at {string.Join(", ", targets.OfType<string>())}");
    }

    // ── The live number of pods ───────────────────────────────────────────────
    //
    // An autoscaled Deployment is generated without spec.replicas, so that applying it leaves the number of pods to the
    // autoscaler. Two things are left for Deployify to do. The first apply after turning autoscaling on takes the field away
    // that the apply before it set, and a Deployment without one runs a single pod. And the autoscaler ignores a Deployment
    // with 0 replicas, which a stopped service has, and a new one that was rolled back.

    /// <summary>
    /// Before an apply: the pods the service runs now (0 when it isn't there). Also makes kubectl forget that an earlier apply
    /// set <c>spec.replicas</c>, so this one doesn't remove it.
    /// </summary>
    internal static async Task<int> BeforeApplyAsync(KubectlRunner kubectl, KubernetesServiceManifest svc, CancellationToken ct)
    {
        if (svc.Autoscaler is null || await kubectl.GetDeploymentJsonAsync(svc.ServiceName, svc.Namespace, ct) is not { } json)
        {
            return 0;
        }

        if (WithoutAppliedReplicas(json) is { } lastApplied)
        {
            await kubectl.AnnotateAsync("deployment", svc.ServiceName, svc.Namespace, LastApplied, lastApplied, ct);
        }

        return KubernetesDeploymentStatus.Parse(json).SpecReplicas;
    }

    /// <summary>kubectl's record of the last apply without <c>spec.replicas</c>, or null when it has none.</summary>
    internal static string? WithoutAppliedReplicas(string deploymentJson)
    {
        if (JsonNode.Parse(deploymentJson)?["metadata"]?["annotations"]?[LastApplied]?.GetValue<string>() is not { } text)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text) is JsonObject applied && applied["spec"] is JsonObject spec && spec.Remove("replicas")
                ? applied.ToJsonString()
                : null;
        }
        catch (JsonException)
        {
            return null; // not kubectl's: it will say so itself
        }
    }

    /// <summary>
    /// After an apply: scales the Deployment up to <paramref name="pods"/>, and at least to the autoscaler's minimum, when it has
    /// fewer. The health gate then waits for those pods, rather than passing on the first one.
    /// </summary>
    internal static async Task KeepPodsAsync(KubectlRunner kubectl, KubernetesServiceManifest svc, int pods, CancellationToken ct)
    {
        if (svc.Autoscaler is not { } autoscaler || await kubectl.GetDeploymentJsonAsync(svc.ServiceName, svc.Namespace, ct) is not { } json)
        {
            return;
        }

        var wanted = Math.Clamp(pods, autoscaler.MinReplicas, autoscaler.MaxReplicas);
        if (KubernetesDeploymentStatus.Parse(json).SpecReplicas < wanted)
        {
            await kubectl.ScaleDeploymentAsync(svc.ServiceName, svc.Namespace, wanted, ct);
        }
    }

    /// <summary>
    /// For a plan: that the service is scaled to 0, which the autoscaler leaves as it is and an apply doesn't. Null when it runs.
    /// </summary>
    internal static async Task<string?> DescribeStoppedAsync(KubectlRunner kubectl, KubernetesServiceManifest svc, CancellationToken ct)
        => svc.Autoscaler is { } autoscaler && await kubectl.GetDeploymentJsonAsync(svc.ServiceName, svc.Namespace, ct) is { } json &&
           KubernetesDeploymentStatus.Parse(json).SpecReplicas == 0
            ? string.Create(CultureInfo.InvariantCulture, $"scaled to 0 pods; apply starts it with {autoscaler.MinReplicas}")
            : null;
}
