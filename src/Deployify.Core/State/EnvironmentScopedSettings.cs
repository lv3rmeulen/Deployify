using System;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;

namespace Deployify.Core.State;

/// <summary>
/// Settings that name what an environment owns in a place several environments share, so an
/// environment must not inherit them unchanged from the one it extends. With the base's values, PR
/// environments would deploy over each other and over the base: the Kubernetes targets' namespaces
/// (<c>{namespacePrefix}-{service}</c>, and destroying one would delete the others'), their Ingress and
/// Route hosts, the jobs of the Nomad targets (named after their service in one Nomad namespace, and in
/// Consul's catalog), the Container Apps of the Azure Container Apps target (named after their service in one
/// resource group), the services and jobs of the Cloud Run target (named after their service in one project
/// and region), secrets kept under an explicit Key Vault or Secret Manager <c>secretPrefix</c>, the
/// folder an explicit <c>gitops.path</c> gives the Argo CD and Flux targets in their config repository, and an
/// explicit app or database cluster of the DigitalOcean plugin.
/// </summary>
/// <remarks>
/// Applied only when an extending environment is created (<see cref="Services.StateManager.CreateExtending"/>),
/// never when one is loaded: an environment already in the state file keeps the namespaces
/// and job names it deployed to. Its own layer holds the new value, so <c>deployify env set</c> can still change it.
/// </remarks>
public static class EnvironmentScopedSettings
{
    /// <summary>The Kubernetes targets' default prefix, used when the base doesn't set one.</summary>
    internal const string DefaultNamespacePrefix = "deployify";

    /// <summary>
    /// Gives <paramref name="environment"/>, a new environment holding its base's settings
    /// (<paramref name="inherited"/>, as JSON), names of its own where the base's would be shared.
    /// </summary>
    public static void Scope(JsonObject inherited, string environment)
    {
        ScopeSecretPrefixes(inherited, NamespaceLabel(environment));
        ScopeGitOpsPath(inherited, NamespaceLabel(environment));
        ScopeAzureResourceGroup(inherited, NamespaceLabel(environment));
        ScopeDigitalOcean(inherited, NamespaceLabel(environment));
        ScopeNamePrefix(inherited, "nomad", DeploymentTargetType.Names.Nomad, "jobPrefix", NamespaceLabel(environment));
        ScopeNamePrefix(inherited, "nomadconsul", DeploymentTargetType.Names.NomadConsul, "jobPrefix", NamespaceLabel(environment));
        ScopeNamePrefix(inherited, "aca", DeploymentTargetType.Names.AzureContainerApps, "appPrefix", NamespaceLabel(environment));
        ScopeNamePrefix(inherited, "cloudrun", DeploymentTargetType.Names.CloudRun, "servicePrefix", NamespaceLabel(environment));
        if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.TargetConfig)) is not { } targetKey ||
            inherited[targetKey] is not JsonObject targetConfig ||
            EnvironmentInheritance.FindKey(targetConfig, "kubernetes") is not { } kubernetesKey ||
            targetConfig[kubernetesKey] is not JsonObject kubernetes)
        {
            return;
        }

        var prefixKey = EnvironmentInheritance.FindKey(kubernetes, "namespacePrefix");
        var basePrefix = prefixKey is not null && kubernetes[prefixKey] is JsonValue value &&
                         value.TryGetValue<string>(out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured.Trim()
            : DefaultNamespacePrefix;
        kubernetes[prefixKey ?? "NamespacePrefix"] = NamespacePrefix(environment, basePrefix);

        // Spelled like the prefix's key (the state file is camelCase; older ones aren't).
        var camel = prefixKey is [var first, ..] && char.IsLower(first);

        // Hosts of its own that the base's *.{domain} wildcard still covers: api-pr-42.example.com.
        var suffixKey = EnvironmentInheritance.FindKey(kubernetes, "ingressHostSuffix");
        var baseSuffix = suffixKey is not null && kubernetes[suffixKey] is JsonValue suffix && suffix.TryGetValue<string>(out var s)
            ? s.Trim()
            : "";
        kubernetes[suffixKey ?? (camel ? "ingressHostSuffix" : "IngressHostSuffix")] = $"-{NamespaceLabel(environment)}{baseSuffix}";
    }

    /// <summary>
    /// An explicit <c>gitops.path</c> (Argo CD and Flux) becomes <c>{path}-{label}</c>: <c>deployify/prod</c> for
    /// <c>pr-42</c> gets <c>deployify/prod-pr-42</c>. The default, <c>deployify/{environment}</c>, already follows
    /// the environment; with an explicit one every PR environment would write its services into the base's
    /// folder, which the base's Applications or Kustomizations deploy.
    /// </summary>
    private static void ScopeGitOpsPath(JsonObject inherited, string label)
    {
        if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.TargetConfig)) is { } targetKey &&
            inherited[targetKey] is JsonObject targetConfig &&
            EnvironmentInheritance.FindKey(targetConfig, "gitops") is { } gitopsKey && targetConfig[gitopsKey] is JsonObject gitops &&
            EnvironmentInheritance.FindKey(gitops, "path") is { } pathKey &&
            gitops[pathKey] is JsonValue value && value.TryGetValue<string>(out var path) && !string.IsNullOrWhiteSpace(path))
        {
            gitops[pathKey] = $"{path.Trim().Replace('\\', '/').TrimEnd('/')}-{label}";
        }
    }

    /// <summary>
    /// An explicit <c>aca.azureResourceGroup</c> becomes <c>{group}-{label}</c>. The names of the Azure resources an
    /// AppHost describes follow from their resource group, so in the base's a PR environment would get the base's
    /// database. Without an explicit one, the group follows the <c>appPrefix</c>, which is scoped too.
    /// </summary>
    private static void ScopeAzureResourceGroup(JsonObject inherited, string label)
    {
        if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.TargetConfig)) is { } targetKey &&
            inherited[targetKey] is JsonObject targetConfig &&
            EnvironmentInheritance.FindKey(targetConfig, "aca") is { } acaKey && targetConfig[acaKey] is JsonObject aca &&
            EnvironmentInheritance.FindKey(aca, "azureResourceGroup") is { } groupKey &&
            aca[groupKey] is JsonValue value && value.TryGetValue<string>(out var group) && !string.IsNullOrWhiteSpace(group))
        {
            aca[groupKey] = $"{group.Trim()}-{label}";
        }
    }

    /// <summary>
    /// An explicit <c>digitalocean.appName</c> becomes <c>{app}-{label}</c>, and an explicit <c>clusterName</c> of a
    /// database <c>{cluster}-{label}</c>. With the base's, a PR environment would deploy over the base's app, be
    /// destroyed with it, and use its data. The defaults already follow the environment's name.
    /// </summary>
    private static void ScopeDigitalOcean(JsonObject inherited, string label)
    {
        if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.TargetConfig)) is not { } targetKey ||
            inherited[targetKey] is not JsonObject targetConfig ||
            EnvironmentInheritance.FindKey(targetConfig, "digitalocean") is not { } sectionKey ||
            targetConfig[sectionKey] is not JsonObject section)
        {
            return;
        }

        AddLabel(section, "appName", 32);
        if (EnvironmentInheritance.FindKey(section, "databases") is { } databasesKey && section[databasesKey] is JsonObject databases)
        {
            foreach (var database in databases.Select(d => d.Value).OfType<JsonObject>())
            {
                AddLabel(database, "clusterName", 63);
            }
        }

        void AddLabel(JsonObject settings, string name, int maxLength)
        {
            if (EnvironmentInheritance.FindKey(settings, name) is { } key && settings[key] is JsonValue value &&
                value.TryGetValue<string>(out var current) && !string.IsNullOrWhiteSpace(current))
            {
                settings[key] = ShortNames.Fit($"{current.Trim()}-{label}", maxLength);
            }
        }
    }

    /// <summary>
    /// A name prefix (<paramref name="key"/>) becomes <c>{label}</c>, or <c>{label}-{prefix}</c> when the base has
    /// one: <c>pr-42</c> runs <c>pr-42-api</c> next to the base's <c>api</c>. The Nomad targets' <c>jobPrefix</c>: a
    /// prefix and not a Nomad namespace, because creating a namespace takes a management token, and Consul's
    /// catalog isn't divided by it. Azure Container Apps' <c>appPrefix</c>: a prefix and not a resource group and
    /// Container Apps environment of its own, which take minutes to create and count against a quota.
    /// Cloud Run's <c>servicePrefix</c>: a prefix and not a project or region of its own, which would need their own
    /// VPC, service accounts and IAM bindings.
    /// An environment on <paramref name="target"/> without a <paramref name="section"/> gets one for it.
    /// </summary>
    private static void ScopeNamePrefix(JsonObject inherited, string section, string target, string key, string label)
    {
        var targetKey = EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.TargetConfig));
        var targetConfig = targetKey is null ? null : inherited[targetKey] as JsonObject;
        var sectionKey = targetConfig is null ? null : EnvironmentInheritance.FindKey(targetConfig, section);
        if (sectionKey is null || targetConfig![sectionKey] is not JsonObject nomad)
        {
            if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.Target)) is not { } nameKey ||
                inherited[nameKey] is not JsonValue name || !name.TryGetValue<string>(out var current) ||
                !string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (targetConfig is null)
            {
                inherited[targetKey ?? nameof(EnvironmentConfig.TargetConfig)] = targetConfig = [];
            }

            targetConfig[sectionKey ?? section] = nomad = [];
        }

        var prefixKey = EnvironmentInheritance.FindKey(nomad, key);
        var prefix = prefixKey is not null && nomad[prefixKey] is JsonValue value &&
                     value.TryGetValue<string>(out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? $"{label}-{configured.Trim()}"
            : label;

        // Spelled like the section's other keys (the state file is camelCase; older ones aren't).
        var camel = nomad.Any(p => p.Key is [var first, ..] && char.IsLower(first));
        nomad[prefixKey ?? (camel ? key : char.ToUpperInvariant(key[0]) + key[1..])] = prefix;
    }

    /// <summary>
    /// An explicit <c>secretPrefix</c> of Key Vault or GCP Secret Manager becomes <c>{label}-{prefix}</c>.
    /// Their defaults already follow the environment (its namespace prefix or its name); an explicit one
    /// would have every PR environment write the base's secrets.
    /// </summary>
    private static void ScopeSecretPrefixes(JsonObject inherited, string label)
    {
        if (EnvironmentInheritance.FindKey(inherited, nameof(EnvironmentConfig.Secrets)) is not { } secretsKey ||
            inherited[secretsKey] is not JsonObject secrets)
        {
            return;
        }

        foreach (var store in new[] { nameof(SecretsConfig.KeyVault), nameof(SecretsConfig.GcpSecretManager) })
        {
            if (EnvironmentInheritance.FindKey(secrets, store) is { } storeKey && secrets[storeKey] is JsonObject settings &&
                EnvironmentInheritance.FindKey(settings, "secretPrefix") is { } prefixKey &&
                settings[prefixKey] is JsonValue value && value.TryGetValue<string>(out var prefix) && !string.IsNullOrWhiteSpace(prefix))
            {
                settings[prefixKey] = $"{label}-{prefix.Trim()}";
            }
        }
    }

    /// <summary>
    /// <c>{environment}-{basePrefix}</c>, with the environment name made a valid part of a namespace
    /// (<c>pr-42</c> extending <c>preview</c> gets <c>pr-42-preview</c>). The targets count every labelled
    /// namespace starting with <c>{prefix}-</c> as the environment's own, so the result must never start
    /// with <c>{basePrefix}-</c>, or the base would plan to delete it: <c>prod-eu</c> extending <c>prod</c>
    /// gets <c>eu-prod</c>, and a name that would still start that way gets <c>{basePrefix}{environment}</c>.
    /// </summary>
    public static string NamespacePrefix(string environment, string basePrefix)
    {
        var label = NamespaceLabel(environment);
        var baseDash = basePrefix + "-";
        if (label.StartsWith(baseDash, StringComparison.OrdinalIgnoreCase) && label.Length > baseDash.Length)
        {
            label = label[baseDash.Length..];
        }

        var prefix = $"{label}-{basePrefix}";
        return prefix.StartsWith(baseDash, StringComparison.OrdinalIgnoreCase) ? basePrefix + label : prefix;
    }

    /// <summary>
    /// <paramref name="environment"/> as a namespace can hold it: lowercase letters, digits and single
    /// '-' (so <c>PR_42</c> becomes <c>pr-42</c>), or <c>env</c> when nothing is left.
    /// </summary>
    public static string NamespaceLabel(string environment)
    {
        var name = new StringBuilder();
        foreach (var c in environment.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                name.Append(c);
            }
            else if (name.Length > 0 && name[^1] != '-')
            {
                name.Append('-');
            }
        }

        var label = name.ToString().Trim('-');
        return label.Length > 0 ? label : "env";
    }
}
