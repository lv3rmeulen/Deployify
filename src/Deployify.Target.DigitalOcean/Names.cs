using System.Linq;
using System.Text.RegularExpressions;

namespace Deployify.Target.DigitalOcean;

/// <summary>App Platform naming rules for apps, components and databases.</summary>
public static partial class Names
{
    /// <summary>The longest name an app, component or database can have.</summary>
    public const int MaxLength = 32;

    /// <summary>True when <paramref name="name"/> is a valid app or component name.</summary>
    public static bool IsValid(string name) => Pattern().IsMatch(name);

    /// <summary>
    /// The closest valid name: lowercase, anything other than letters and digits turned into
    /// '-', trimmed to 32 characters. Aspire names are usually valid already.
    /// </summary>
    public static string Component(string name)
    {
        var cleaned = Clean(name);
        if (cleaned.Length > MaxLength)
        {
            cleaned = cleaned[..MaxLength].TrimEnd('-');
        }

        if (cleaned.Length == 0 || !char.IsAsciiLetter(cleaned[0]))
        {
            cleaned = ("c-" + cleaned).TrimEnd('-');
        }

        return cleaned.Length < 2 ? cleaned + "0" : cleaned;
    }

    /// <summary><paramref name="name"/> in lowercase letters, digits and single '-', whatever its length.</summary>
    internal static string Clean(string name)
    {
        var cleaned = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        return Dashes().Replace(cleaned, "-").Trim('-');
    }

    [GeneratedRegex("^[a-z][a-z0-9-]{0,30}[a-z0-9]$")]
    private static partial Regex Pattern();

    [GeneratedRegex("-{2,}")]
    private static partial Regex Dashes();
}
