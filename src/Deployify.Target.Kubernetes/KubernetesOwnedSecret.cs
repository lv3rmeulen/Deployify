using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.SecretBackends;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// The Secret Deployify writes for a service (<c>{service}-secrets</c>), with the Inline or
/// KubernetesSecret backend. It is server-side applied from memory: client-side apply would copy
/// every value into the <c>last-applied-configuration</c> annotation, and with <c>stringData</c>
/// it would never remove a key the service no longer has.
/// </summary>
internal static class KubernetesOwnedSecret
{
    /// <summary>Where client-side <c>kubectl apply</c> keeps a copy of what it applied, values included.</summary>
    internal const string LastAppliedAnnotation = "kubectl.kubernetes.io/last-applied-configuration";

    /// <summary>
    /// Server-side applies the Secret with exactly <paramref name="data"/>, after removing what
    /// server-side apply can't: keys it no longer has and kubectl's last-applied annotation. Both
    /// are left by an earlier client-side apply, or by another field manager, and the API server
    /// keeps an existing annotation up to date on every server-side apply. Returns the new resourceVersion.
    /// </summary>
    public static async Task<string> ApplyAsync(
        IKubernetesSecretClient cluster, string namespaceName, string name,
        IReadOnlyDictionary<string, SensitiveValue> data, IReadOnlyDictionary<string, string> labels, CancellationToken ct)
    {
        await RemoveStaleAsync(cluster, namespaceName, name, data.Keys, ct);
        return await cluster.ServerSideApplyAsync(KubernetesSecretManifest.Build(namespaceName, name, data, labels), ct);
    }

    /// <summary>
    /// Removes the keys of a live Secret that aren't in <paramref name="keys"/>, and kubectl's
    /// last-applied annotation, in one merge patch. Writes nothing when there is neither, so an
    /// unchanged Secret keeps its resourceVersion.
    /// </summary>
    public static async Task RemoveStaleAsync(
        IKubernetesSecretClient cluster, string namespaceName, string name, IEnumerable<string> keys, CancellationToken ct)
    {
        if (await cluster.GetSecretShapeAsync(namespaceName, name, ct) is not { } live)
        {
            return;
        }

        var wanted = keys.ToHashSet(StringComparer.Ordinal);
        var stale = live.Keys.Where(k => !wanted.Contains(k)).Order(StringComparer.Ordinal).ToList();
        if (stale.Count == 0 && !live.HasLastApplied)
        {
            return;
        }

        var patch = new JsonObject();
        if (live.HasLastApplied)
        {
            patch["metadata"] = new JsonObject { ["annotations"] = new JsonObject { [LastAppliedAnnotation] = null } };
        }

        if (stale.Count > 0)
        {
            var removed = new JsonObject();
            foreach (var key in stale)
            {
                removed[key] = null;
            }

            patch["data"] = removed;
        }

        await cluster.PatchSecretAsync(namespaceName, name, patch.ToJsonString(), ct);
    }

    /// <summary>The Inline backend's values: what <c>secret.yaml</c> holds.</summary>
    public static IReadOnlyDictionary<string, SensitiveValue> InlineValues(KubernetesServiceManifest svc)
        => svc.SecretEnv.ToDictionary(e => e.Key, e => new SensitiveValue(e.Value.ToString()), StringComparer.Ordinal);

    /// <summary>The labels Deployify puts on a service's Secret (with <c>managed-by</c>, which the builder adds).</summary>
    public static Dictionary<string, string> Labels(KubernetesServiceManifest svc)
        => new() { ["app"] = svc.ServiceName };

    /// <summary>Applies an Inline service's Secret, as <c>secret.yaml</c> describes it; see <see cref="ApplyAsync"/>.</summary>
    public static Task<string> ApplyInlineAsync(IKubernetesSecretClient cluster, KubernetesServiceManifest svc, CancellationToken ct)
        => ApplyAsync(cluster, svc.Namespace, KubernetesManifestGenerator.SecretName(svc), InlineValues(svc), Labels(svc), ct);

    /// <summary>
    /// The step that applies an Inline service's Secret, for the apply helpers to run once its
    /// namespace exists; null for other backends, whose files hold no Secret.
    /// </summary>
    public static Func<CancellationToken, Task>? InlineStep(KubernetesServiceManifest svc, IKubernetesSecretClient cluster)
        => svc.WritesSecretManifest ? ct => ApplyInlineAsync(cluster, svc, ct) : null;

    /// <summary>
    /// How applying an Inline service's Secret would change the live one, by key name only (no
    /// value is ever shown), or null when it wouldn't. <c>kubectl diff</c> can't be used: it
    /// compares a client-side apply, which would show the last-applied annotation, values and all.
    /// </summary>
    public static Task<string?> DescribeInlineChangeAsync(
        IKubernetesSecretClient cluster, KubernetesServiceManifest svc, CancellationToken ct)
        => DescribeChangeAsync(cluster, svc.Namespace, KubernetesManifestGenerator.SecretName(svc), InlineValues(svc), ct);

    /// <summary>
    /// How <see cref="ApplyAsync"/> with <paramref name="desired"/> would change the live Secret,
    /// by key name only, or null when it wouldn't.
    /// </summary>
    public static async Task<string?> DescribeChangeAsync(
        IKubernetesSecretClient cluster, string namespaceName, string name,
        IReadOnlyDictionary<string, SensitiveValue> desired, CancellationToken ct)
    {
        var live = await cluster.GetSecretDataAsync(namespaceName, name, ct);
        var lines = KeyChanges($"Secret {name}", desired, live).ToList();
        if (live is not null && (await cluster.GetSecretShapeAsync(namespaceName, name, ct))?.HasLastApplied == true)
        {
            lines.Add($"~ Secret {name}: last-applied annotation removed");
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// One line per key that writing <paramref name="desired"/> over <paramref name="live"/> (null when
    /// there is nothing yet) would add, remove or change, naming the key and never its value.
    /// </summary>
    public static IEnumerable<string> KeyChanges(
        string what, IReadOnlyDictionary<string, SensitiveValue> desired, IReadOnlyDictionary<string, SensitiveValue>? live)
    {
        if (live is null)
        {
            yield return $"+ {what}: created with {string.Join(", ", desired.Keys.Order(StringComparer.Ordinal))}";
            yield break;
        }

        foreach (var key in desired.Keys.Union(live.Keys).Order(StringComparer.Ordinal))
        {
            var change = (desired.TryGetValue(key, out var want), live.TryGetValue(key, out var have)) switch
            {
                (true, false) => "added",
                (false, true) => "removed",
                _ when want!.Reveal() != have!.Reveal() => "changed",
                _ => null
            };
            if (change is not null)
            {
                yield return $"~ {what}: {key} {change}";
            }
        }
    }
}
