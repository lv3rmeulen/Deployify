using System;
using System.Security.Cryptography;
using System.Text;

namespace Deployify.Target.CloudRun;

/// <summary>
/// The Cloud Run service (or job) that runs an Aspire service. Without a
/// <see cref="CloudRunTargetConfig.ServicePrefix"/> it is the service's own name; with one,
/// <c>{prefix}-{service}</c>, so environments that share a project and region (PR environments next
/// to their base) keep their own services.
/// </summary>
public static class CloudRunNames
{
    /// <summary>Cloud Run service names are at most 49 characters.</summary>
    public const int MaxLength = 49;

    public static string Resource(string? prefix, string service)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return service;
        }

        // Lowercase letters, digits and single '-', starting with a letter and not ending with '-'.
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
            result = "s-" + result;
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
    /// The Aspire service a Cloud Run service or job runs, when it is one of this prefix's: from its
    /// <see cref="CloudRunManifestGenerator.ServiceLabel"/>, or for one from before that label, its name (less the
    /// prefix). Null for one that belongs to another prefix.
    /// </summary>
    public static string? Service(string? prefix, string resourceName, string? serviceLabel)
    {
        var service = serviceLabel;
        if (string.IsNullOrEmpty(service))
        {
            var head = string.IsNullOrWhiteSpace(prefix) ? "" : Resource(prefix, "x")[..^1];
            if (!resourceName.StartsWith(head, StringComparison.Ordinal))
            {
                return null;
            }

            service = resourceName[head.Length..];
        }

        return Resource(prefix, service) == resourceName ? service : null;
    }
}
