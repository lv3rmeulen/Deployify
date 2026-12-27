using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Deployify.Core.Models;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// The names Kubernetes accepts, checked before anything is generated: a name kubectl would
/// reject otherwise passed generate, validate and plan, and failed only at apply, sometimes in
/// the middle of a rollout. Names are checked, never changed: a renamed service would need its
/// peers' addresses, its state and its <c>--service</c> name changed with it.
/// </summary>
internal static partial class KubernetesNames
{
    /// <summary>The longest DNS label, and the longest label value.</summary>
    internal const int MaxLabel = 63;

    /// <summary>The longest suffix a service's own name gets in a label value: <c>{service}-preview</c>.</summary>
    internal static readonly int CandidateSuffix = KubernetesTrafficShifter.PreviewName("").Length;

    // A Service's name is a DNS-1035 label (it must start with a letter); the namespace a DNS-1123 label.
    [GeneratedRegex("^[a-z]([-a-z0-9]*[a-z0-9])?$")]
    private static partial Regex Dns1035Label();

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    private static partial Regex Dns1123Label();

    [GeneratedRegex("^-[a-z0-9]([-a-z0-9]*[a-z0-9])?$")]
    private static partial Regex HostSuffix();

    /// <summary>
    /// Throws, listing every problem, when the namespace prefix or a service's name can't be used
    /// for the objects Deployify makes from it. <paramref name="exposed"/> names the services with an
    /// external HTTP endpoint, which get an Ingress or Route.
    /// </summary>
    public static void Check(
        EnvironmentConfig config, KubernetesTargetConfig cfg, IEnumerable<string> services, IReadOnlyCollection<string>? exposed = null)
    {
        var problems = new List<string>();
        var prefix = cfg.NamespacePrefix;
        if (!Dns1123Label().IsMatch(prefix))
        {
            problems.Add($"kubernetes.namespacePrefix '{prefix}' must be lowercase letters, digits and '-', " +
                         "starting and ending with a letter or digit.");
        }

        var suffix = cfg.IngressHostSuffix?.Trim();
        if (!string.IsNullOrEmpty(suffix) && !HostSuffix().IsMatch(suffix))
        {
            problems.Add($"kubernetes.ingressHostSuffix '{suffix}' must be '-' followed by lowercase letters, digits and '-', " +
                         "ending with a letter or digit, such as '-pr-42'.");
        }

        var shared = cfg.SharedNamespace ? cfg.Namespace!.Trim() : null;
        if (shared is not null && (!Dns1123Label().IsMatch(shared) || shared.Length > MaxLabel))
        {
            problems.Add($"kubernetes.namespace '{shared}' isn't a namespace name: lowercase letters, digits and '-', " +
                         $"starting and ending with a letter or digit, at most {MaxLabel} characters.");
        }

        services = [.. services];

        // A host is generated only with a domain; then its first label must fit a DNS label too.
        var hosts = !string.IsNullOrWhiteSpace(cfg.IngressBaseDomain) ||
                    (cfg.Routes is { Enabled: true } routes && !string.IsNullOrWhiteSpace(routes.BaseDomain));

        foreach (var name in services)
        {
            if (!Dns1035Label().IsMatch(name))
            {
                problems.Add($"'{name}' isn't a valid Kubernetes name: it names the service's Deployment, Service and " +
                             "namespace, which take lowercase letters, digits and '-', starting with a letter and ending " +
                             "with a letter or digit. Rename the resource in the AppHost.");
                continue;
            }

            var ns = KubernetesManifestGenerator.NamespaceFor(cfg, name);
            if (shared is null && ns.Length > MaxLabel)
            {
                problems.Add($"'{name}' would deploy to namespace {ns}, which is {ns.Length} characters; Kubernetes allows " +
                             $"{MaxLabel}. Shorten the resource name or kubernetes.namespacePrefix.");
            }

            var hostLabel = KubernetesManifestGenerator.HostLabel(cfg, name);
            if (hosts && hostLabel.Length > MaxLabel)
            {
                problems.Add($"'{name}' would get the host {hostLabel}.…, whose first part is {hostLabel.Length} characters; DNS allows " +
                             $"{MaxLabel}. Shorten the resource name or kubernetes.ingressHostSuffix.");
            }

            // Without a domain, OpenShift makes the host {route}-{namespace}.{apps domain} itself, and
            // refuses the Route (InvalidHost) when that first part is too long for DNS.
            if (!hosts && cfg.Routes is { Enabled: true } && exposed?.Contains(name, StringComparer.Ordinal) == true &&
                ns.Length <= MaxLabel && $"{name}-{ns}" is { Length: > MaxLabel } generated)
            {
                var over = generated.Length - MaxLabel;
                var shorterPrefix = prefix.Length > over
                    ? $", use a kubernetes.namespacePrefix at least {over} characters shorter than '{prefix}',"
                    : "";
                problems.Add($"'{name}' would get the host OpenShift makes up, {generated}.<apps domain>, whose first part is " +
                             $"{generated.Length} characters; DNS allows {MaxLabel}, so OpenShift would refuse its Route. Set " +
                             $"routes.baseDomain (the host is then {hostLabel}.<domain>){shorterPrefix} or shorten the " +
                             "resource name.");
            }

            if (UsesCandidates(config, name) && name.Length + CandidateSuffix > MaxLabel)
            {
                problems.Add($"'{name}' is {name.Length} characters; with a canary or blue-green rollout its candidate is " +
                             $"labelled {KubernetesTrafficShifter.PreviewName(name)}, and a label value may have at most " +
                             $"{MaxLabel}, so the name at most {MaxLabel - CandidateSuffix}. Shorten the resource name.");
            }
        }

        // In one namespace, a canary or preview is named after its service with a suffix, which
        // another service may already have: their Deployments and Services would replace each other.
        if (shared is not null)
        {
            foreach (var name in services.Where(n => UsesCandidates(config, n)))
            {
                foreach (var candidate in new[] { KubernetesTrafficShifter.CanaryName(name), KubernetesTrafficShifter.PreviewName(name) }
                             .Where(c => services.Contains(c, StringComparer.Ordinal)))
                {
                    problems.Add($"'{candidate}' and '{name}' can't share namespace {shared}: a canary or blue-green rollout of " +
                                 $"'{name}' makes objects named {candidate}, which would replace the service's own. Rename one of them " +
                                 "in the AppHost, or give each service a namespace of its own (no kubernetes.namespace).");
                }
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
    }

    /// <summary>A canary or blue-green rollout, whose candidate is named after the service with a suffix.</summary>
    private static bool UsesCandidates(EnvironmentConfig config, string service)
    {
        try
        {
            return RolloutStrategies.For(config, service).Kind != RolloutStrategyKind.Rolling;
        }
        catch (FormatException)
        {
            return false; // a broken rollout setting is reported where the rollout reads it
        }
    }

    /// <summary>
    /// A container port name Kubernetes accepts (an IANA service name): at most 15 lowercase letters,
    /// digits and single hyphens, with at least one letter, and not one of <paramref name="taken"/>,
    /// which it is then added to. Ports are only ever referred to through this name, so it can be
    /// derived from the endpoint's.
    /// </summary>
    public static string PortName(string endpoint, ISet<string> taken)
    {
        var name = CollapseHyphens(new string(endpoint.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray())).Trim('-');
        if (!name.Any(char.IsAsciiLetter))
        {
            name = name.Length == 0 ? "port" : $"p-{name}";
        }

        name = Fit(name, 15);
        for (var n = 2; !taken.Add(name); n++)
        {
            var suffix = $"-{n}";
            name = Fit($"{Fit(name, 15 - suffix.Length)}{suffix}", 15);
        }

        return name;
    }

    private static string Fit(string name, int length) => name.Length <= length ? name : name[..length].TrimEnd('-');

    private static string CollapseHyphens(string name)
    {
        while (name.Contains("--", StringComparison.Ordinal))
        {
            name = name.Replace("--", "-", StringComparison.Ordinal);
        }

        return name;
    }
}
