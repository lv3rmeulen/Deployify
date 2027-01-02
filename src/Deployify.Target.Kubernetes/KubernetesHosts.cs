using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Deployify.Target.Kubernetes;

/// <summary>A host a service is reached at from outside the cluster, and the path on it that leads to the service.</summary>
public sealed class KubernetesHost
{
    /// <summary>The host, e.g. "www.example.com", or "*.example.com" for every name right under a domain.</summary>
    public string Host { get; set; } = "";

    /// <summary>
    /// The path whose requests go to the service, with everything below it: "/" for all. The service gets the
    /// request's path unchanged, this part included.
    /// </summary>
    public string Path { get; set; } = "/";

    public override string ToString() => Path == "/" ? Host : Host + Path;
}

/// <summary>The hosts of a service's Ingress, HTTPRoute or Route, from its settings.</summary>
internal static partial class KubernetesHosts
{
    /// <summary>
    /// <paramref name="given"/> as <paramref name="service"/> is served at: normalized, checked, and made the
    /// environment's own with its <c>ingressHostSuffix</c>. A host with a suffix and no domain is left out.
    /// </summary>
    public static IReadOnlyList<KubernetesHost> Resolve(
        string service, IEnumerable<KubernetesHost> given, string? suffix, string? baseDomain)
    {
        var hosts = new List<KubernetesHost>();
        foreach (var one in given)
        {
            var host = (one.Host ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (!IsHost(host))
            {
                throw KubernetesServiceSettings.Invalid(service, $"have the host '{one.Host}', which isn't a DNS name such as www.example.com " +
                                                                 "(without a scheme, port or path).");
            }

            var path = NormalizePath(service, one.Path);
            if (Scoped(host, suffix, baseDomain) is not { } own)
            {
                continue;
            }

            if (!IsHost(own))
            {
                throw KubernetesServiceSettings.Invalid(service, $"have the host {host}, which would become {own} with this environment's " +
                                                                 "ingressHostSuffix. That is too long for DNS: shorten either of them.");
            }

            if (!hosts.Any(h => h.Host == own && h.Path == path))
            {
                hosts.Add(new KubernetesHost { Host = own, Path = path });
            }
        }

        return hosts;
    }

    private static string NormalizePath(string service, string? path)
    {
        path = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!Path().IsMatch(path) || path.Contains("//", StringComparison.Ordinal) ||
            path.Split('/').Any(segment => segment is "." or ".."))
        {
            throw KubernetesServiceSettings.Invalid(service, $"have the path '{path}', which must start with '/' and be a plain path such as /api, " +
                                                             "without a wildcard, query or expression.");
        }

        return path.Length == 1 ? path : path.TrimEnd('/');
    }

    /// <summary>
    /// The environment's own version of a host, for one with an <c>ingressHostSuffix</c> (<c>-pr-42</c>), which the same
    /// host in another environment doesn't have. It stays under <paramref name="baseDomain"/>, and one level deep where
    /// the host was, so the domain's wildcard DNS and certificate cover it:
    /// <list type="bullet">
    /// <item><c>www.example.com</c> becomes <c>www-pr-42.example.com</c>, as a generated host does;</item>
    /// <item><c>example.com</c>, the domain itself, <c>pr-42.example.com</c>;</item>
    /// <item><c>www.shop.com</c>, under another domain, <c>www-shop-com-pr-42.example.com</c>.</item>
    /// </list>
    /// Services that share a host still do. Null without a domain to put it under.
    /// </summary>
    internal static string? Scoped(string host, string? suffix, string? baseDomain)
    {
        suffix = suffix?.Trim();
        if (string.IsNullOrEmpty(suffix))
        {
            return host;
        }

        var domain = baseDomain?.Trim().Trim('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(domain))
        {
            return null;
        }

        var label = suffix.TrimStart('-');
        if (host == domain)
        {
            return $"{label}.{domain}";
        }

        var wildcard = host.StartsWith("*.", StringComparison.Ordinal);
        var name = wildcard ? host[2..] : host;
        if (wildcard && name == domain)
        {
            return $"*.{label}.{domain}";
        }

        if (name.EndsWith("." + domain, StringComparison.Ordinal))
        {
            var under = name[..^(domain.Length + 1)].Split('.');
            under[0] += suffix;
            name = $"{string.Join('.', under)}.{domain}";
        }
        else
        {
            name = $"{name.Replace('.', '-')}{suffix}.{domain}";
        }

        return wildcard ? "*." + name : name;
    }

    /// <summary>
    /// Throws when two services ask for the same host and path: the controller would send all its requests to one of
    /// them, or refuse the second.
    /// </summary>
    public static void CheckConflicts(IEnumerable<KubernetesServiceManifest> services)
    {
        var problems = services.SelectMany(s => s.Hosts.Select(h => (Address: h.ToString(), s.ServiceName)))
            .GroupBy(h => h.Address, StringComparer.Ordinal).Where(g => g.Count() > 1)
            .Select(g => $"{string.Join(" and ", g.Select(s => $"'{s.ServiceName}'"))} are both served at {g.Key}. Give each a host or a path of " +
                         "its own (AddHost in the AppHost, or hosts in kubernetes.services).").ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
    }

    private static bool IsHost(string host) => host.Length <= 253 && Host().IsMatch(host);

    // Two labels at least; each at most 63 characters. A wildcard only as the whole first one.
    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([-a-z0-9]{0,61}[a-z0-9])?\.)+[a-z0-9]([-a-z0-9]{0,61}[a-z0-9])?$")]
    private static partial Regex Host();

    // What both an Ingress and an HTTPRoute take as a literal prefix.
    [GeneratedRegex(@"^/[A-Za-z0-9/\-._~!$&'()+,;=:@%]*$")]
    private static partial Regex Path();
}
