using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Which namespaces belong to an environment. Every service namespace Deployify creates is named
/// <c>{namespacePrefix}-{service}</c> and labelled with its service, so a namespace belongs to the
/// environment with prefix <c>p</c> only when it carries Deployify's label and its name is exactly
/// <c>p-{its deployify/service label}</c>. Matching on the name's prefix alone would also take in
/// another environment's namespaces: with prefix <c>shop</c>, <c>shop-staging-api</c> (service <c>api</c>
/// of the environment with prefix <c>shop-staging</c>) would look like a service <c>staging-api</c>,
/// and prune or destroy would delete it.
/// </summary>
public static class KubernetesNamespaces
{
    public const string ManagedByLabel = "app.kubernetes.io/managed-by";
    public const string ManagedByValue = "deployify";
    public const string ServiceLabel = "deployify/service";

    /// <summary>
    /// On a namespace whose service was removed without <c>--volumes</c>: only its PersistentVolumeClaims
    /// are left, with the data. It is no longer a deployed service, so plans don't list it; deploying the
    /// service again takes the label off and finds the data, and destroy --volumes deletes it.
    /// </summary>
    public const string DataOnlyLabel = "deployify/data-only";

    /// <summary>The labels of a service's namespace.</summary>
    public static Dictionary<string, string> Labels(string service) => new(StringComparer.Ordinal)
    {
        [ManagedByLabel] = ManagedByValue,
        [ServiceLabel] = service
    };

    /// <summary>
    /// True when namespace <paramref name="name"/>, with <paramref name="labels"/>, is a service namespace of the
    /// environment with <paramref name="prefix"/>; one holding only kept data counts with <paramref name="includeDataOnly"/>.
    /// </summary>
    public static bool Owns(string prefix, string name, IReadOnlyDictionary<string, string> labels, bool includeDataOnly = false)
        => (includeDataOnly || !IsDataOnly(labels)) && labels.TryGetValue(ManagedByLabel, out var managedBy) && managedBy == ManagedByValue &&
           labels.TryGetValue(ServiceLabel, out var service) && !string.IsNullOrEmpty(service) &&
           string.Equals(name, $"{prefix}-{service}", StringComparison.Ordinal);

    /// <summary>True when the namespace only holds a removed service's data: see <see cref="DataOnlyLabel"/>.</summary>
    public static bool IsDataOnly(IReadOnlyDictionary<string, string>? labels)
        => labels is not null && labels.TryGetValue(DataOnlyLabel, out var value) && value == "true";

    /// <summary>
    /// Why <paramref name="service"/> can't deploy to its namespace <paramref name="name"/>, or null.
    /// It can't when the namespace is Deployify's for another service: two environments whose
    /// prefix and service names run together (<c>shop</c> + <c>staging-api</c>, <c>shop-staging</c> + <c>api</c>)
    /// give the same name, and deploying would take the namespace from the other.
    /// </summary>
    public static string? Conflict(string service, string name, IReadOnlyDictionary<string, string>? labels)
    {
        if (labels is null ||
            !labels.TryGetValue(ManagedByLabel, out var managedBy) || managedBy != ManagedByValue ||
            !labels.TryGetValue(ServiceLabel, out var owner) || string.IsNullOrEmpty(owner) ||
            owner == service)
        {
            return null;
        }

        var ownerPrefix = name.EndsWith("-" + owner, StringComparison.Ordinal) ? name[..^(owner.Length + 1)] : null;
        return $"Namespace {name} already holds Deployify's service '{owner}'" +
               (ownerPrefix is null ? "" : $" of the environment with namespace prefix '{ownerPrefix}'") +
               $", so '{service}' can't be deployed there without taking it over. Give one of the environments " +
               "another kubernetes.namespacePrefix (deployify env set <name> --kubernetes-namespace-prefix).";
    }

    /// <summary>
    /// The names of the namespaces in <paramref name="json"/> (<c>kubectl get namespaces -o json</c>, a
    /// <c>List</c> or <c>NamespaceList</c>) that belong to the environment with <paramref name="prefix"/>.
    /// </summary>
    public static IReadOnlyList<string> Owned(string json, string prefix, bool includeDataOnly = false)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. items.EnumerateArray()
                .Select(i => (Name: Name(i), Labels: LabelsOf(i)))
                .Where(n => n.Name is not null && Owns(prefix, n.Name, n.Labels, includeDataOnly))
                .Select(n => n.Name!)
                .Order(StringComparer.Ordinal)
        ];
    }

    /// <summary>An object's <c>metadata.name</c>.</summary>
    internal static string? Name(JsonElement obj)
        => obj.TryGetProperty("metadata", out var m) && m.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()
            : null;

    /// <summary>An object's <c>metadata.labels</c>, empty when it has none.</summary>
    public static IReadOnlyDictionary<string, string> LabelsOf(JsonElement obj)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (obj.TryGetProperty("metadata", out var m) && m.TryGetProperty("labels", out var l) && l.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in l.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String)
                {
                    labels[p.Name] = p.Value.GetString()!;
                }
            }
        }

        return labels;
    }
}
