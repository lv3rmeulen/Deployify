using System.Linq;
using System.Text.RegularExpressions;

namespace Deployify.Target.Radius;

/// <summary>Naming rules for Radius resources, which become Kubernetes object names.</summary>
public static partial class Names
{
    private const int MaxLength = 63;

    /// <summary>True when <paramref name="name"/> is a valid Radius resource name.</summary>
    public static bool IsValid(string name) => Pattern().IsMatch(name);

    /// <summary>
    /// The closest valid name: lowercase, anything other than letters and digits turned into
    /// '-', trimmed to 63 characters. Aspire names are usually valid already.
    /// </summary>
    public static string Resource(string name)
    {
        var cleaned = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        cleaned = Dashes().Replace(cleaned, "-").Trim('-');
        if (cleaned.Length > MaxLength)
        {
            cleaned = cleaned[..MaxLength].TrimEnd('-');
        }

        if (cleaned.Length == 0 || !char.IsAsciiLetter(cleaned[0]))
        {
            cleaned = ("r-" + cleaned).TrimEnd('-');
        }

        return cleaned.Length < 2 ? cleaned + "0" : cleaned;
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{0,61}[a-z0-9]$")]
    private static partial Regex Pattern();

    [GeneratedRegex("-{2,}")]
    private static partial Regex Dashes();
}
