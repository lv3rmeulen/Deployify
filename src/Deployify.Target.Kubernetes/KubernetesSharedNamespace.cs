using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Single-namespace mode (<c>kubernetes.namespace</c>): every service of an environment in one
/// namespace that already exists, such as the one OpenShift project a team is given. Without a
/// namespace per service, what is whose is decided differently:
/// <list type="bullet">
/// <item>The namespace is an environment's once a ConfigMap, <see cref="MarkerName"/>, names it. The
/// first write claims it; another environment's writes are refused. To any other environment the
/// namespace holds nothing of its own, so its plans show only new services and its destroy deletes
/// nothing.</item>
/// <item>A service's objects are those carrying the environment's label (<see cref="EnvironmentLabel"/>)
/// and <c>app: {service}</c>, which Helm, unlike <c>app.kubernetes.io/managed-by</c>, leaves as they are.
/// A service with only PersistentVolumeClaims left was removed with its data kept.</item>
/// <item>An object the environment would write over that isn't the environment's, such as another
/// team's Deployment of the same name, stops the deploy (<see cref="EnsureNotTakenAsync"/>).</item>
/// </list>
/// Nothing here reads, labels, creates or deletes the namespace itself, so the account needs no
/// rights outside it.
/// </summary>
public static class KubernetesSharedNamespace
{
    /// <summary>The ConfigMap that says which environment the namespace is.</summary>
    public const string MarkerName = "deployify-environment";

    /// <summary>The marker's key holding the environment's name.</summary>
    public const string MarkerKey = "environment";

    /// <summary>The name of an environment that has none (one not read from a state file).</summary>
    public const string DefaultEnvironment = "default";

    /// <summary>
    /// The label on every object Deployify generates for a shared namespace: the environment's name, as a
    /// label value (<see cref="LabelValue"/>).
    /// </summary>
    public const string EnvironmentLabel = "deployify/environment";

    /// <summary>The label telling the marker apart from a service's objects.</summary>
    internal const string RoleLabel = "deployify/role";

    /// <summary>The kinds a service's objects are found among, PersistentVolumeClaims included.</summary>
    internal const string ServiceKinds = "deployments,jobs,services,configmaps,serviceaccounts,persistentvolumeclaims";

    /// <summary>The environment a section's namespace is claimed for.</summary>
    public static string EnvironmentOf(KubernetesTargetConfig cfg)
        => string.IsNullOrWhiteSpace(cfg.EnvironmentName) ? DefaultEnvironment : cfg.EnvironmentName.Trim();

    /// <summary>
    /// <paramref name="environment"/> as a label value: itself when it is one (at most 63 letters, digits,
    /// '-', '_' and '.', starting and ending with a letter or digit); otherwise its valid characters with a
    /// hash of the name, so two names never share a value.
    /// </summary>
    public static string LabelValue(string environment)
    {
        var clean = new string(environment.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray())
            .Trim('-', '_', '.');
        if (clean == environment && clean.Length is > 0 and <= 63)
        {
            return clean;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(environment)))[..8];
        clean = clean.Length > 54 ? clean[..54].TrimEnd('-', '_', '.') : clean;
        return clean.Length == 0 ? hash : $"{clean}-{hash}";
    }

    /// <summary>The label selector of the environment's objects.</summary>
    public static string Selector(KubernetesTargetConfig cfg) => $"{EnvironmentLabel}={LabelValue(EnvironmentOf(cfg))}";

    /// <summary>
    /// Throws when the namespace has a Deployment or Service named <paramref name="service"/> that isn't
    /// <paramref name="environment"/>'s: in a namespace of its own a service can't meet someone else's
    /// objects, here it can, and a deploy would take them over.
    /// </summary>
    public static async Task EnsureNotTakenAsync(
        IKubernetesSecretClient cluster, string ns, string environment, string service, CancellationToken ct)
    {
        var value = LabelValue(environment);
        foreach (var kind in new[] { "deployment", "service" })
        {
            if (await cluster.GetLabelsAsync(kind, ns, service, ct) is { } labels &&
                labels.GetValueOrDefault(EnvironmentLabel) != value)
            {
                throw new InvalidOperationException(
                    $"Namespace {ns} already has a {kind} named {service} that isn't environment '{environment}''s " +
                    $"(it has no {EnvironmentLabel}={value} label), so '{service}' isn't deployed over it. " +
                    "Rename the service in the AppHost, or remove that " + kind + " if it is left over.");
            }
        }
    }

    /// <summary>The environment <paramref name="ns"/> is claimed for, or null when none is.</summary>
    public static async Task<string?> OwnerAsync(IKubernetesSecretClient cluster, string ns, CancellationToken ct)
        => (await cluster.GetConfigMapDataAsync(ns, MarkerName, ct))?.GetValueOrDefault(MarkerKey);

    /// <summary>
    /// Claims <paramref name="ns"/> for <paramref name="environment"/> before anything of it is written
    /// there. Throws when another environment has it, or when the namespace can't be written to
    /// (it doesn't exist, or the account has no rights in it).
    /// </summary>
    public static async Task ClaimAsync(IKubernetesSecretClient cluster, string ns, string environment, CancellationToken ct)
    {
        var owner = await OwnerAsync(cluster, ns, ct);
        if (owner == environment)
        {
            return;
        }

        if (owner is not null)
        {
            throw new InvalidOperationException(Taken(ns, owner, environment));
        }

        try
        {
            await cluster.ServerSideApplyAsync(MarkerJson(ns, environment), ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(
                $"Couldn't claim namespace {ns} (kubernetes.namespace) for environment '{environment}': {ex.Message}. " +
                "With kubernetes.namespace, Deployify doesn't create the namespace: it must exist, and this account must " +
                $"be able to write to it (on OpenShift: oc new-project {ns}, or the admin role on the project).", ex);
        }
    }

    /// <summary>Why <paramref name="environment"/> can't deploy to <paramref name="ns"/>, which <paramref name="owner"/> has.</summary>
    internal static string Taken(string ns, string owner, string environment)
        => $"Namespace {ns} belongs to environment '{owner}' (its ConfigMap {MarkerName} says so), so environment " +
           $"'{environment}' can't deploy there: two environments in one namespace would replace each other's services. " +
           $"Give this environment a namespace of its own (kubernetes.namespace). If '{owner}' is gone, delete the " +
           $"ConfigMap: kubectl delete configmap {MarkerName} -n {ns}";

    /// <summary>
    /// The environment's services in its shared namespace, and the services of it removed with their
    /// data kept (only their PersistentVolumeClaims left). Both empty when the namespace isn't the
    /// environment's. Throws when the cluster can't be asked.
    /// </summary>
    public static async Task<(IReadOnlyList<string> Services, IReadOnlyList<string> DataOnly)> FindAsync(
        KubectlRunner kubectl, KubernetesTargetConfig cfg, CancellationToken ct)
    {
        var ns = cfg.Namespace!.Trim();
        if (await OwnerAsync(kubectl, ns, ct) != EnvironmentOf(cfg))
        {
            return ([], []);
        }

        return Services(await kubectl.GetManagedObjectsInNamespaceJsonAsync(ServiceKinds, ns, ct, Selector(cfg)));
    }

    /// <summary>
    /// Gives the namespace up once nothing of the environment is left in it, so another environment
    /// may use it. Returns whether it did.
    /// </summary>
    public static async Task<bool> ReleaseAsync(KubectlRunner kubectl, KubernetesTargetConfig cfg, CancellationToken ct)
    {
        var ns = cfg.Namespace!.Trim();
        var (services, dataOnly) = await FindAsync(kubectl, cfg, ct);
        if (services.Count > 0 || dataOnly.Count > 0 || await OwnerAsync(kubectl, ns, ct) != EnvironmentOf(cfg))
        {
            return false;
        }

        await kubectl.DeleteAsync("configmap", ns, MarkerName, ct);
        return true;
    }

    /// <summary>
    /// The services in <paramref name="liveJson"/> (<c>kubectl get … -o json</c> of
    /// <see cref="ServiceKinds"/>), by their <c>app</c> label, and those with only claims left.
    /// </summary>
    internal static (IReadOnlyList<string> Services, IReadOnlyList<string> DataOnly) Services(string liveJson)
    {
        var services = new SortedSet<string>(StringComparer.Ordinal);
        var claims = new SortedSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(liveJson))
        {
            return ([], []);
        }

        using var doc = JsonDocument.Parse(liveJson);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return ([], []);
        }

        foreach (var item in items.EnumerateArray())
        {
            var labels = KubernetesNamespaces.LabelsOf(item);
            // A canary or preview (app: {service}-canary) is its service's, not a service of its own.
            if (!labels.TryGetValue("app", out var app) || string.IsNullOrEmpty(app) || labels.ContainsKey(RoleLabel) ||
                labels.ContainsKey(Manifests.CandidateManifests.CandidateOfLabel))
            {
                continue;
            }

            var kind = item.TryGetProperty("kind", out var k) ? k.GetString() : null;
            (kind == "PersistentVolumeClaim" ? claims : services).Add(app);
        }

        return ([.. services], [.. claims.Except(services)]);
    }

    /// <summary>The marker ConfigMap, as JSON for a server-side apply.</summary>
    internal static string MarkerJson(string ns, string environment) => new JsonObject
    {
        ["apiVersion"] = "v1",
        ["kind"] = "ConfigMap",
        ["metadata"] = new JsonObject
        {
            ["name"] = MarkerName,
            ["namespace"] = ns,
            ["labels"] = new JsonObject
            {
                [KubernetesNamespaces.ManagedByLabel] = KubernetesNamespaces.ManagedByValue,
                [RoleLabel] = "environment"
            }
        },
        ["data"] = new JsonObject { [MarkerKey] = environment }
    }.ToJsonString();
}
