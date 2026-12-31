using System;
using System.Security.Cryptography;
using System.Text;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The Container App (or job) that runs a service. Without an <see cref="AcaTargetConfig.AppPrefix"/> it
/// is the service's own name; with one, <c>{prefix}-{service}</c>, so environments that share a resource
/// group and Container Apps environment (PR environments next to their base) keep their own apps.
/// </summary>
public static class AcaNames
{
    /// <summary>Container App names are at most 32 characters.</summary>
    public const int MaxLength = 32;

    public static string App(string? prefix, string service)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return service;
        }

        // Lowercase letters, digits and single '-', starting with a letter ('--' separates revisions).
        var raw = $"{prefix.Trim()}-{service}".ToLowerInvariant();
        var name = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            var next = char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) ? c : '-';
            if (next == '-' && (name.Length == 0 || name[^1] == '-'))
            {
                continue;
            }

            name.Append(next);
        }

        var result = name.ToString().TrimEnd('-');
        if (result.Length == 0 || !char.IsAsciiLetterLower(result[0]))
        {
            result = "a-" + result;
        }

        if (result.Length <= MaxLength)
        {
            return result;
        }

        // Shortened, with a hash of the full name so two long names stay apart.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..6].ToLowerInvariant();
        return $"{result[..(MaxLength - 7)].TrimEnd('-')}-{hash}";
    }

    /// <summary>
    /// The service an app runs, when it is one of this prefix's apps: from its
    /// <see cref="AcaOwnership.ServiceTag"/>, or for apps from before that tag, its name (less the prefix).
    /// Null for an app that belongs to another prefix.
    /// </summary>
    public static string? Service(string? prefix, string appName, string? serviceTag)
    {
        var service = serviceTag;
        if (string.IsNullOrEmpty(service))
        {
            var head = string.IsNullOrWhiteSpace(prefix) ? "" : App(prefix, "") + "-";
            if (!appName.StartsWith(head, StringComparison.Ordinal))
            {
                return null;
            }

            service = appName[head.Length..];
        }

        return App(prefix, service) == appName ? service : null;
    }
}
