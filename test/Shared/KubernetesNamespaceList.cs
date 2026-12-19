using System.Linq;
using System.Text.Json;

namespace Deployify.Tests.Shared;

/// <summary><c>kubectl get namespaces -o json</c> output, for fakes answering the managed-namespace query.</summary>
internal static class KubernetesNamespaceList
{
    /// <summary>
    /// Deployify's service namespaces, each with the labels the targets give it: the name is
    /// <c>{prefix}-{service}</c>, so the service is what follows <paramref name="prefix"/>.
    /// </summary>
    public static string Of(string prefix, params string[] namespaces)
        => Json([.. namespaces.Select(n => (n, n.StartsWith(prefix + "-") ? n[(prefix.Length + 1)..] : null))]);

    /// <summary>Namespaces with Deployify's label and the given <c>deployify/service</c> label (none when null).</summary>
    public static string Json(params (string Name, string? Service)[] namespaces)
        => JsonSerializer.Serialize(new
        {
            apiVersion = "v1",
            kind = "List",
            items = namespaces.Select(n => new
            {
                kind = "Namespace",
                metadata = new
                {
                    name = n.Name,
                    labels = n.Service is null
                        ? new System.Collections.Generic.Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "deployify" }
                        : new System.Collections.Generic.Dictionary<string, string>
                        {
                            ["app.kubernetes.io/managed-by"] = "deployify", ["deployify/service"] = n.Service
                        }
                }
            })
        });
}
