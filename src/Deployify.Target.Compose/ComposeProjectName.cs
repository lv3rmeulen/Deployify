using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Deployify.Target.Compose;

/// <summary>
/// Docker Compose project names: lowercase letters, digits, <c>-</c> and <c>_</c>, starting with a letter or
/// digit. Compose refuses any other <c>-p</c>, so Deployify checks <see cref="ComposeTargetConfig.ProjectName"/>
/// before it runs Compose, and <c>deployify init</c> suggests a name that fits.
/// </summary>
public static partial class ComposeProjectName
{
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]*$")]
    private static partial Regex Valid();

    public static bool IsValid(string name) => Valid().IsMatch(name);

    /// <summary>A valid project name close to <paramref name="name"/>: lowercase, other characters as <c>-</c>.</summary>
    public static string Normalize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            sb.Append(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' ? c : '-');
        }

        var normalized = sb.ToString().TrimStart('_', '-');
        return normalized.Length > 0 ? normalized : "deployify";
    }

    /// <summary>Throws, with a valid name to use instead, when <paramref name="name"/> isn't a valid project name.</summary>
    public static void EnsureValid(string name)
    {
        if (!IsValid(name))
        {
            throw new InvalidOperationException(
                $"compose.projectName '{name}' isn't a name Docker Compose accepts: use lowercase letters, digits, '-' and '_', " +
                $"starting with a letter or digit, such as '{Normalize(name)}'. Changing it deploys to a new Compose project.");
        }
    }
}
