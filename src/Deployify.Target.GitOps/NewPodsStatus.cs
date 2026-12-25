using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Deployify.Target.Kubernetes;

namespace Deployify.Target.GitOps;

/// <summary>
/// Why a service's Deployment, as the controller applied it, can't become ready, read from the
/// cluster rather than from the controller. Argo CD reports a Deployment Degraded, and Flux a health
/// check failed, only once a deadline has passed (the Deployment's <c>progressDeadlineSeconds</c>,
/// Flux's <c>timeout</c>); until then a pod that crashes or can't pull its image looks like one still
/// starting. Only the pods of the Deployment's current ReplicaSet count, and only reasons that
/// don't clear by themselves: an old pod crashing during the switch, or a pull that fails once, is
/// not a failure.
/// </summary>
internal static class NewPodsStatus
{
    /// <summary>Waiting reasons that mean the container won't start without a change.</summary>
    private static readonly HashSet<string> s_stuckReasons = new(StringComparer.Ordinal)
    {
        "CrashLoopBackOff", "ImagePullBackOff", "InvalidImageName"
    };

    /// <summary>
    /// The reason the Deployment's current pods can't become ready, or null when there is none (yet).
    /// </summary>
    /// <param name="deploymentJson">The Deployment, <c>kubectl get deployment -o json</c>.</param>
    /// <param name="replicaSetsJson">Its ReplicaSets, a <c>kubectl get replicasets -o json</c> list.</param>
    /// <param name="podsJson">Its pods, a <c>kubectl get pods -o json</c> list.</param>
    public static string? Problem(string deploymentJson, string replicaSetsJson, string podsJson)
    {
        var deployment = KubernetesDeploymentStatus.Parse(deploymentJson);
        if (deployment.ObservedGeneration < deployment.Generation || deployment.RolloutRevision is not { } revision)
        {
            // The deployment controller hasn't taken up the change: its current pods are the old version.
            return null;
        }

        if (deployment.ProgressDeadlineMessage is { } deadline)
        {
            return deadline;
        }

        using var replicaSets = JsonDocument.Parse(replicaSetsJson);
        var hash = Items(replicaSets.RootElement)
            .Where(rs => Str(rs, "metadata", "annotations", "deployment.kubernetes.io/revision") == revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Select(rs => Str(rs, "metadata", "labels", "pod-template-hash"))
            .FirstOrDefault(h => h is not null);
        if (hash is null)
        {
            return null;
        }

        using var pods = JsonDocument.Parse(podsJson);
        foreach (var pod in Items(pods.RootElement)
                     .Where(p => Str(p, "metadata", "labels", "pod-template-hash") == hash && Str(p, "metadata", "deletionTimestamp") is null)
                     .OrderBy(p => Str(p, "metadata", "name"), StringComparer.Ordinal))
        {
            foreach (var container in Arr(pod, "status", "initContainerStatuses").Concat(Arr(pod, "status", "containerStatuses")))
            {
                if (Str(container, "state", "waiting", "reason") is { } reason && s_stuckReasons.Contains(reason))
                {
                    return $"pod {Str(pod, "metadata", "name")}: container {Str(container, "name")} is in {reason}{Detail(container, reason)}";
                }
            }
        }

        return null;
    }

    /// <summary>What the container last did (its exit code), or what the kubelet says about the image.</summary>
    private static string Detail(JsonElement container, string reason)
    {
        if (reason == "CrashLoopBackOff" &&
            container.TryGetProperty("lastState", out var last) && last.TryGetProperty("terminated", out var terminated) &&
            terminated.TryGetProperty("exitCode", out var code) && code.ValueKind == JsonValueKind.Number)
        {
            var why = Str(terminated, "reason");
            return $" (it exited with code {code.GetInt32()}{(why is null ? "" : $", {why}")})";
        }

        return Str(container, "state", "waiting", "message") is { Length: > 0 } message ? $": {message}" : "";
    }

    private static IEnumerable<JsonElement> Items(JsonElement list) => Arr(list, "items");

    private static IEnumerable<JsonElement> Arr(JsonElement element, params string[] path)
    {
        foreach (var name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return [];
            }
        }

        return element.ValueKind == JsonValueKind.Array ? element.EnumerateArray().ToList() : [];
    }

    private static string? Str(JsonElement element, params string[] path) => ArgoCdManifests.Get(element, path);
}
