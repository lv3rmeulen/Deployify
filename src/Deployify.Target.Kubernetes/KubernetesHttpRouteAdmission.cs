using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Whether the Gateway accepted a service's HTTPRoutes. As with an OpenShift Route
/// (<see cref="KubernetesRouteAdmission"/>), applying one only stores it: the Gateway's controller then accepts it or
/// refuses it, most often because the Gateway doesn't allow routes from the service's namespace, and says so in
/// <c>status.parents</c>. A refused route serves nothing while the apply and the pods look fine.
/// </summary>
internal static class KubernetesHttpRouteAdmission
{
    /// <summary>The answer to one HTTPRoute: null while there is none for its current version, "" when it is accepted, or why it isn't.</summary>
    internal static string? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var generation = root.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("generation", out var g) ? g.GetInt64() : 0;
        if (!root.TryGetProperty("status", out var status) || !status.TryGetProperty("parents", out var parents) ||
            parents.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? refused = null;
        foreach (var conditions in parents.EnumerateArray()
                     .Select(p => p.TryGetProperty("conditions", out var c) && c.ValueKind == JsonValueKind.Array ? c.EnumerateArray().ToList() : []))
        {
            // An answer about an earlier version of the route says nothing about this one.
            var current = conditions.Where(c => !c.TryGetProperty("observedGeneration", out var seen) || seen.GetInt64() >= generation).ToList();
            if (Condition(current, "Accepted") is not { } accepted)
            {
                continue;
            }

            if (Text(accepted, "status") == "True")
            {
                // Accepted, but leading nowhere: its Service can't be used.
                if (Condition(current, "ResolvedRefs") is not { } resolved || Text(resolved, "status") != "False")
                {
                    return "";
                }

                accepted = resolved;
            }

            if (Text(accepted, "status") == "False")
            {
                refused ??= string.Join(": ", new[] { Text(accepted, "reason"), Text(accepted, "message") }.Where(t => !string.IsNullOrWhiteSpace(t)))
                    is { Length: > 0 } why ? why : "no reason given";
            }
        }

        return refused;

        static JsonElement? Condition(IEnumerable<JsonElement> conditions, string type)
            => conditions.Where(c => Text(c, "type") == type).Select(c => (JsonElement?)c).FirstOrDefault();

        static string? Text(JsonElement element, string name)
            => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    /// <summary>
    /// Waits for the answer about each of <paramref name="svc"/>'s HTTPRoutes. Returns null when they are accepted, or when
    /// no controller answered in time (logged as a warning); otherwise why one was refused, ready to report.
    /// </summary>
    public static async Task<string?> CheckAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, ILogger logger, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        if (svc.Gateway is not { } gateway)
        {
            return null;
        }

        var attempts = (int)Math.Ceiling(KubernetesRouteAdmission.Timeout / KubernetesRouteAdmission.Interval);
        foreach (var route in Manifests.KubernetesManifestBuilder.HttpRouteNames(svc))
        {
            for (var attempt = 1; ; attempt++)
            {
                string? json;
                try
                {
                    json = await kubectl.GetJsonAsync(KubernetesPruner.HttpRoutes, svc.Namespace, route, ct);
                }
                catch (InvalidOperationException ex)
                {
                    logger.LogWarning("Could not read the HTTPRoute {Route} to see whether the Gateway accepted it: {Message}", route, ex.Message);
                    return null;
                }

                if (json is null)
                {
                    logger.LogWarning("The HTTPRoute {Route} isn't there after the apply, so whether the Gateway accepts it is unknown.", route);
                    return null;
                }

                var answer = Parse(json);
                if (answer == "")
                {
                    break;
                }

                if (answer is not null)
                {
                    return $"The Gateway {gateway.In(svc.Namespace)} refused the HTTPRoute {svc.Namespace}/{route} of '{svc.ServiceName}' ({answer}), " +
                           "so it serves nothing." +
                           (answer.StartsWith("NotAllowedByListeners", StringComparison.Ordinal)
                               ? " Its listener must allow routes from this namespace (allowedRoutes.namespaces)."
                               : answer.StartsWith("NoMatching", StringComparison.Ordinal)
                                   ? " Check kubernetes.gateway.sectionName, and the hosts the Gateway's listeners take."
                                   : "");
                }

                if (attempt >= attempts)
                {
                    logger.LogWarning(
                        "No controller has accepted the HTTPRoute {Route} after {Seconds} seconds, so it may not serve anything yet. Does the " +
                        "Gateway {Gateway} exist? Check with: kubectl get httproute {Route} -n {Namespace} -o yaml",
                        route, (int)KubernetesRouteAdmission.Timeout.TotalSeconds, gateway.In(svc.Namespace), route, svc.Namespace);
                    return null;
                }

                await delay(KubernetesRouteAdmission.Interval, ct);
            }
        }

        return null;
    }
}
