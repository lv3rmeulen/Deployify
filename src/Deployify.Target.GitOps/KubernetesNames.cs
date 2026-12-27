using System.Text.RegularExpressions;

namespace Deployify.Target.GitOps;

/// <summary>
/// Kubernetes' own rules for the names the GitOps targets write into the controller's objects and
/// pass to kubectl: a namespace is a DNS label, other object names DNS subdomains. Checking them
/// up front turns a typo into a message about the setting, rather than YAML that says something
/// else or an object the cluster rejects.
/// </summary>
internal static partial class KubernetesNames
{
    /// <summary>A namespace: lowercase letters, digits and '-', starting and ending with a letter or digit, at most 63.</summary>
    public static bool IsLabel(string? name) => name is { Length: > 0 and <= 63 } && Label().IsMatch(name);

    /// <summary>An object name: DNS labels joined by '.', at most 253.</summary>
    public static bool IsSubdomain(string? name) => name is { Length: > 0 and <= 253 } && Subdomain().IsMatch(name);

    /// <summary>Why <paramref name="value"/> of <paramref name="setting"/> isn't a namespace, or null.</summary>
    public static string? NamespaceProblem(string setting, string? value)
        => IsLabel(value)
            ? null
            : $"{setting} '{value}' isn't a Kubernetes namespace name: use lowercase letters, digits and '-', " +
              "starting and ending with a letter or digit, at most 63 characters.";

    /// <summary>Why <paramref name="value"/> of <paramref name="setting"/> isn't an object name, or null.</summary>
    public static string? NameProblem(string setting, string? value)
        => IsSubdomain(value)
            ? null
            : $"{setting} '{value}' isn't a Kubernetes object name: use lowercase letters, digits, '-' and '.', " +
              "starting and ending with a letter or digit, at most 253 characters.";

    /// <summary>
    /// The name of a service's Application or Kustomization: <c>{namespacePrefix}-{service}</c>, which is
    /// also its namespace unless every service shares one (kubernetes.namespace).
    /// </summary>
    public static string RegistrationName(Deployify.Target.Kubernetes.KubernetesTargetConfig cfg, string service)
        => $"{cfg.NamespacePrefix}-{service}";

    /// <summary>
    /// With kubernetes.namespace, why a service's Application or Kustomization name isn't valid, or null.
    /// Otherwise it is the service's namespace, which the Kubernetes target checks already. Argo CD puts it
    /// in a label, so it must be a DNS label.
    /// </summary>
    public static string? RegistrationNameProblem(Deployify.Target.Kubernetes.KubernetesTargetConfig cfg, string service)
        => !cfg.SharedNamespace || IsLabel(RegistrationName(cfg, service))
            ? null
            : $"'{service}' would be registered as '{RegistrationName(cfg, service)}' (kubernetes.namespacePrefix, '-', " +
              "the service), which isn't a valid name: at most 63 lowercase letters, digits and '-'. Shorten " +
              "kubernetes.namespacePrefix or the service's name.";

    [GeneratedRegex("^[a-z0-9]([-a-z0-9]*[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Label();

    [GeneratedRegex(@"^[a-z0-9]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Subdomain();
}
