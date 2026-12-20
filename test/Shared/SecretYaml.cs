using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Deployify.Tests.Shared;

/// <summary>Reads the values of a generated Secret's <c>data</c>, which are base64.</summary>
internal static class SecretYaml
{
    /// <summary>Each key of the Secret's <c>data</c> with its decoded value.</summary>
    public static Dictionary<string, string> Data(string yaml)
    {
        var lines = yaml.ReplaceLineEndings("\n").Split('\n');
        var start = Array.IndexOf(lines, "data:");
        if (start < 0)
        {
            return [];
        }

        return lines.Skip(start + 1)
            .TakeWhile(l => l.StartsWith("  ", StringComparison.Ordinal))
            .Select(l => (Key: l[..l.IndexOf(':')].Trim(), Value: l[(l.IndexOf(':') + 1)..].Trim().Trim('"')))
            .ToDictionary(e => e.Key, e => Encoding.UTF8.GetString(Convert.FromBase64String(e.Value)), StringComparer.Ordinal);
    }

    /// <summary>All the decoded values, one per line, to look for a secret in.</summary>
    public static string Values(string yaml) => string.Join("\n", Data(yaml).Values);
}
