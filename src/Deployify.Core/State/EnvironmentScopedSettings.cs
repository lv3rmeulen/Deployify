using System;
using System.Text;
using System.Text.Json.Nodes;
using Deployify.Core.Models;

namespace Deployify.Core.State;

/// <summary>
/// Settings that name what an environment owns in a place several environments share, so an
/// environment must not inherit them unchanged from the one it extends. The Kubernetes targets
/// put every service in <c>{namespacePrefix}-{service}</c> and treat every labelled namespace under
/// the prefix as theirs: with the base's prefix, PR environments would deploy over each other and
/// over the base, and destroying one would delete the others' namespaces.
/// </summary>
/// <remarks>
/// Applied only when an extending environment is created (<see cref="Services.StateManager.CreateExtending"/>),
/// never when one is loaded: an environment already in the state file keeps the namespaces it
/// deployed to. Its own layer holds the new value, so <c>deployify env set</c> can still change it.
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
