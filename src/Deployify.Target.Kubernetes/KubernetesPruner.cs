using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Kubernetes;

/// <summary>An object in a service's namespace that the service no longer generates.</summary>
public sealed record StaleObject(string Kind, string Name)
{
    public override string ToString() => $"{Kind} {Name}";
}

/// <summary>
/// Removes what a service stopped generating. <c>kubectl apply</c> only creates and updates, so
/// without this an Ingress stayed (and the service stayed public) after <c>generateIngress</c> was
/// turned off or the endpoint stopped being external, and a Secret stayed after its values moved
/// to Vault. After an apply, every object in the service's namespace that carries Deployify's label,
/// is of a kind Deployify writes, and isn't in the service's generated files is deleted, except
/// what Deployify keeps there on purpose:
/// <list type="bullet">
/// <item>the Secret it applies from memory (the KubernetesSecret backend) and the registry Secret;</item>
/// <item>rollback copies, canary and preview objects, and run-once Jobs, which carry labels of their own;</item>
/// <item>Deployify's state and generated parameter values, should a namespace hold them;</item>
/// <item>PersistentVolumeClaims, which hold data: a volume taken out of the AppHost leaves its claim.</item>
/// </list>
/// The Helm and GitOps targets don't need this: Helm and the controllers prune themselves.
/// </summary>
public static class KubernetesPruner
{
    /// <summary>Labels that mark objects Deployify keeps next to the generated ones.</summary>
    private static readonly string[] s_keptLabels =
    [
        "deployify/rollback-of",
        Manifests.CandidateManifests.CandidateOfLabel,
        Manifests.KubernetesManifestBuilder.JobLabel,
        Deployify.Core.State.KubernetesStateBackend.StateLabel
    ];

    /// <summary>The API group of the Secrets Store CSI driver's SecretProviderClass, asked for only when the cluster serves it.</summary>
    internal const string SecretProviderClassApi = "secrets-store.csi.x-k8s.io/v1";

    /// <summary>The Gateway API, which a cluster only serves with its CRDs installed.</summary>
    internal const string GatewayApi = "gateway.networking.k8s.io/v1";

    /// <summary>HTTPRoutes as kubectl names them, by their full name: another API can have a kind of the same name.</summary>
    internal const string HttpRoutes = "httproutes.gateway.networking.k8s.io";

    /// <summary>
    /// The objects in <paramref name="svc"/>'s namespace that the generated <paramref name="files"/> no
    /// longer contain. Throws when the cluster can't be asked.
    /// </summary>
    public static async Task<IReadOnlyList<StaleObject>> FindAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, IEnumerable<string> files, KubernetesTargetConfig config,
        CancellationToken ct)
    {
        var kinds = new List<string> { "deployments", "services", "ingresses", "configmaps", "secrets", "serviceaccounts" };
        if (config.Routes is { Enabled: true })
        {
            kinds.Add("routes");
        }

        if (config.Gateway is not null)
        {
            kinds.Add(HttpRoutes);
        }

        // Asking a cluster without the CSI driver for SecretProviderClasses fails the whole get.
        if (await kubectl.ServesApiCachedAsync(SecretProviderClassApi, ct))
        {
            kinds.Add("secretproviderclasses");
        }

        var live = await kubectl.GetManagedObjectsInNamespaceJsonAsync(string.Join(",", kinds), svc.Namespace, ct);
        var stale = Stale(live, Expected(files), svc);
        if (svc.Autoscaler is null)
        {
            // Left from when the service was autoscaled. It would go on changing the number of pods. An account that may not
            // list autoscalers never made one, and shouldn't need the right to now.
            try
            {
                stale = [.. stale, .. Stale(
                    await kubectl.GetManagedObjectsInNamespaceJsonAsync(KubernetesAutoscaler.Resource, svc.Namespace, ct), Expected(files), svc)];
            }
            catch (InvalidOperationException)
            {
            }
        }

        if (config.Gateway is not null || !await kubectl.ServesApiCachedAsync(GatewayApi, ct))
        {
            return stale;
        }

        // Left from when the environment had a Gateway. An account that may not list HTTPRoutes never made one,
        // and shouldn't need the right to now.
        try
        {
            return [.. stale, .. Stale(await kubectl.GetManagedObjectsInNamespaceJsonAsync(HttpRoutes, svc.Namespace, ct), Expected(files), svc)];
        }
        catch (InvalidOperationException)
        {
            return stale;
        }
    }

    /// <summary>Deletes the HTTPRoutes <paramref name="selector"/> finds, where the cluster has them; as above, without needing the right to when there is no Gateway.</summary>
    internal static async Task DeleteHttpRoutesAsync(
        KubectlRunner kubectl, KubernetesTargetConfig config, string namespaceName, string selector, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            if (await kubectl.ServesApiCachedAsync(GatewayApi, ct))
            {
                await kubectl.DeleteBySelectorAsync(HttpRoutes, namespaceName, selector, timeout, ct);
            }
        }
        catch (InvalidOperationException) when (config.Gateway is null)
        {
        }
    }

    /// <summary>Deletes the stale objects of <paramref name="svc"/> and returns them.</summary>
    public static async Task<IReadOnlyList<StaleObject>> PruneAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, IEnumerable<string> files, KubernetesTargetConfig config,
        CancellationToken ct)
    {
        var stale = await FindAsync(kubectl, svc, files, config, ct);
        foreach (var obj in stale)
        {
            await kubectl.DeleteAsync(obj.Kind == "HTTPRoute" ? HttpRoutes : obj.Kind.ToLowerInvariant(), svc.Namespace, obj.Name, ct);
        }

        return stale;
    }

    /// <summary>The (kind, name) of every manifest among <paramref name="files"/>; other files are skipped.</summary>
    /// <summary>
    /// Deletes the autoscalers with <paramref name="selector"/>. An account that may not touch autoscalers never made one, so it
    /// needs no right to them here either.
    /// </summary>
    internal static async Task DeleteAutoscalersAsync(
        KubectlRunner kubectl, string namespaceName, string selector, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await kubectl.DeleteBySelectorAsync(KubernetesAutoscaler.Resource, namespaceName, selector, timeout, ct);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("forbidden", StringComparison.OrdinalIgnoreCase))
        {
        }
    }

    internal static HashSet<(string Kind, string Name)> Expected(IEnumerable<string> files)
    {
        var expected = new HashSet<(string, string)>();
        foreach (var file in files.Where(f => f.EndsWith(".yaml", StringComparison.Ordinal) && File.Exists(f)))
        {
            var (kind, _, name, _) = Manifests.KubernetesYaml.ReadMetadata(File.ReadAllText(file));
            if (kind.Length > 0 && name.Length > 0)
            {
                expected.Add((kind, name));
            }
        }

        return expected;
    }

    /// <summary>
    /// The objects of <paramref name="liveJson"/> (<c>kubectl get … -o json</c>) that are neither in
    /// <paramref name="expected"/> nor kept on purpose.
    /// </summary>
    internal static IReadOnlyList<StaleObject> Stale(
        string liveJson, IReadOnlySet<(string Kind, string Name)> expected, KubernetesServiceManifest svc)
    {
        if (string.IsNullOrWhiteSpace(liveJson))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(liveJson);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var stale = new List<StaleObject>();
        foreach (var item in items.EnumerateArray())
        {
            var kind = item.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            var name = KubernetesNamespaces.Name(item);
            var labels = KubernetesNamespaces.LabelsOf(item);
            // A shared namespace (kubernetes.namespace) holds every service: only this one's objects are its to prune.
            if (svc.SharedNamespace && (!labels.TryGetValue("app", out var app) || app != svc.ServiceName))
            {
                continue;
            }

            if (kind is null || name is null || expected.Contains((kind, name)) || Kept(kind, name, labels, svc))
            {
                continue;
            }

            stale.Add(new StaleObject(kind, name));
        }

        return [.. stale.OrderBy(s => s.Kind, StringComparer.Ordinal).ThenBy(s => s.Name, StringComparer.Ordinal)];
    }

    private static bool Kept(string kind, string name, IReadOnlyDictionary<string, string> labels, KubernetesServiceManifest svc)
    {
        if (s_keptLabels.Any(labels.ContainsKey))
        {
            return true;
        }

        if (kind != "Secret")
        {
            return false;
        }

        return name == KubernetesSecretStore.DefaultName ||
               (svc.RegistrySecret is { } registry && name == registry.Name) ||
               (svc.UsesSecretRefs && !svc.UsesKeyVaultCsi && name == KubernetesManifestGenerator.SecretName(svc));
    }
}
