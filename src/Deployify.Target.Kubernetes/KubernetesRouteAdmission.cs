using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Whether OpenShift's routers admitted a service's Route. Applying a Route only stores it: a router
/// then admits it, or refuses it (above all <c>HostAlreadyClaimed</c>, when an older Route in another
/// namespace already serves the host), and says which in <c>status.ingress</c>. A refused Route
/// serves nothing while <c>kubectl apply</c> and the Deployment's health both look fine, so
/// Deployify waits for the routers' answer before calling the service deployed.
/// </summary>
internal static class KubernetesRouteAdmission
{
    /// <summary>How often the Route's status is read.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>How long Deployify waits for a router to answer before it warns and carries on.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    internal enum State
    {
        /// <summary>No router has answered for the Route's current host yet.</summary>
        Pending,

        /// <summary>At least one router serves the host.</summary>
        Admitted,

        /// <summary>Every router that answered refused it.</summary>
        Refused
    }

    internal readonly record struct Answer(State State, string? Host = null, string? Reason = null, string? Message = null);

    /// <summary>
    /// Waits for the routers' answer about <paramref name="svc"/>'s Route. Returns null when it was
    /// admitted, or when no router answered within <see cref="Timeout"/> (logged as a warning: with
    /// router sharding none may be meant to); otherwise why it was refused, ready to report.
    /// </summary>
    public static async Task<string?> CheckAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, ILogger logger,
        Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct)
    {
        if (!svc.HasRoute)
        {
            return null;
        }

        var attempts = (int)Math.Ceiling(Timeout / Interval);
        for (var attempt = 1; ; attempt++)
        {
            string? json;
            try
            {
                json = await kubectl.GetJsonAsync("route", svc.Namespace, svc.ServiceName, ct);
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning("Could not read the Route of {Name} to see whether OpenShift admitted it: {Message}",
                    svc.ServiceName, ex.Message);
                return null;
            }

            if (json is null)
            {
                // Deleted since the apply (or never created): there is nothing to wait for.
                logger.LogWarning("The Route of {Name} isn't there after the apply, so whether OpenShift admits it is unknown.",
                    svc.ServiceName);
                return null;
            }

            var answer = Parse(json);
            switch (answer.State)
            {
                case State.Admitted:
                    return null;
                case State.Refused:
                    return Describe(svc, answer);
            }

            if (attempt >= attempts)
            {
                logger.LogWarning(
                    "No OpenShift router has admitted the Route of {Name} after {Seconds} seconds, so it may not serve " +
                    "anything yet. Check it with: oc get route {Name} -n {Namespace} -o yaml",
                    svc.ServiceName, (int)Timeout.TotalSeconds, svc.ServiceName, svc.Namespace);
                return null;
            }

            await delay(Interval, ct);
        }
    }

    /// <summary>
    /// The routers' answer in a Route's JSON. Only entries for the Route's current host count: after
    /// a host change, the entries for the old one are stale until the routers catch up.
    /// </summary>
    internal static Answer Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Answer(State.Pending);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var host = root.TryGetProperty("spec", out var spec) && spec.TryGetProperty("host", out var h) ? h.GetString() : null;
        if (!root.TryGetProperty("status", out var status) || !status.TryGetProperty("ingress", out var ingress) ||
            ingress.ValueKind != JsonValueKind.Array)
        {
            return new Answer(State.Pending, host);
        }

        Answer? refused = null;
        foreach (var entry in ingress.EnumerateArray())
        {
            if (host is not null && entry.TryGetProperty("host", out var entryHost) &&
                !string.Equals(entryHost.GetString(), host, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!entry.TryGetProperty("conditions", out var conditions) || conditions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var admitted = conditions.EnumerateArray().FirstOrDefault(c =>
                c.TryGetProperty("type", out var type) && type.GetString() == "Admitted");
            if (admitted.ValueKind != JsonValueKind.Object || !admitted.TryGetProperty("status", out var value))
            {
                continue;
            }

            if (value.GetString() == "True")
            {
                return new Answer(State.Admitted, host);
            }

            if (value.GetString() == "False")
            {
                refused ??= new Answer(State.Refused, host,
                    admitted.TryGetProperty("reason", out var reason) ? reason.GetString() : null,
                    admitted.TryGetProperty("message", out var message) ? message.GetString() : null);
            }
        }

        return refused ?? new Answer(State.Pending, host);
    }

    private static string Describe(KubernetesServiceManifest svc, Answer answer)
    {
        var why = string.Join(": ", new[] { answer.Reason, answer.Message }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var refused = $"OpenShift's router refused the Route of '{svc.ServiceName}' for {answer.Host ?? "its host"}" +
                      (why.Length > 0 ? $" ({why})" : "") + ", so it serves nothing.";
        return answer.Reason == "HostAlreadyClaimed"
            ? refused + " An older Route in another namespace already serves that host, often another environment " +
              "with the same routes.baseDomain. Give this environment's hosts their own with " +
              "kubernetes.ingressHostSuffix (such as \"-staging\"), or another routes.baseDomain."
            : refused;
    }
}
