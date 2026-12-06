using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Deployify.Target.Fly;

/// <summary>Names of Fly apps and volumes, and image references.</summary>
public static partial class FlyNames
{
    /// <summary>Fly's own registry. Every app has a repository of its own name there.</summary>
    public const string Registry = "registry.fly.io";

    /// <summary>The longest app name Fly accepts: it becomes a DNS label (<c>{app}.fly.dev</c>).</summary>
    public const int MaxAppName = 63;

    /// <summary>Lowercase letters, digits and '-': what Fly accepts in an app name.</summary>
    public static string Clean(string name)
    {
        var cleaned = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        cleaned = Dashes().Replace(cleaned, "-").Trim('-');
        return cleaned.Length == 0 ? "x" : cleaned;
    }

    /// <summary>True when <paramref name="name"/> is a valid Fly app name.</summary>
    public static bool IsValidApp(string name) => name.Length <= MaxAppName && AppName().IsMatch(name);

    /// <summary>
    /// A volume name: lowercase letters, digits and '_', at most 30 characters, as Fly requires.
    /// </summary>
    public static string Volume(string name)
    {
        var cleaned = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]).Trim('_');
        cleaned = cleaned.Length == 0 ? "data" : cleaned;
        return cleaned.Length > 30 ? cleaned[..30] : cleaned;
    }

    /// <summary>
    /// A full image reference: with a registry host (Docker Hub images get <c>docker.io/</c>) and
    /// a tag or digest (<paramref name="defaultTag"/>, else <c>latest</c>).
    /// </summary>
    public static string ImagePath(string image, string? defaultTag)
    {
        var (name, tag, digest) = SplitImage(image);
        var segments = name.Split('/');
        var hasHost = segments.Length > 1 && (segments[0].Contains('.') || segments[0].Contains(':') || segments[0] == "localhost");
        if (!hasHost)
        {
            name = "docker.io/" + (segments.Length == 1 ? "library/" + name : name);
        }

        return digest is not null
            ? $"{name}@{digest}"
            : $"{name}:{tag ?? (string.IsNullOrEmpty(defaultTag) ? "latest" : defaultTag)}";
    }

    /// <summary>True for an image in Fly's registry.</summary>
    public static bool IsFlyRegistry(string image)
        => image.StartsWith(Registry + "/", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(image.TrimEnd('/'), Registry, StringComparison.OrdinalIgnoreCase);

    /// <summary>Splits <c>name[:tag][@digest]</c>. A ':' before the last '/' is a registry port, not a tag.</summary>
    public static (string Name, string? Tag, string? Digest) SplitImage(string image)
    {
        string? digest = null;
        var at = image.IndexOf('@');
        if (at >= 0)
        {
            digest = image[(at + 1)..];
            image = image[..at];
        }

        string? tag = null;
        var colon = image.LastIndexOf(':');
        if (colon > image.LastIndexOf('/'))
        {
            tag = image[(colon + 1)..];
            image = image[..colon];
        }

        return (image, tag, digest);
    }

    /// <summary>The repository name without registry or namespace: <c>postgres</c> for <c>docker.io/library/postgres:17</c>.</summary>
    public static string ShortName(string image)
    {
        var (name, _, _) = SplitImage(image);
        return name[(name.LastIndexOf('/') + 1)..].ToLowerInvariant();
    }

    /// <summary>The leading number of the tag (<c>17</c> for <c>postgres:17.6-alpine</c>), or null.</summary>
    public static string? MajorVersion(string image)
    {
        var (_, tag, _) = SplitImage(image);
        if (tag is null)
        {
            return null;
        }

        var end = 0;
        while (end < tag.Length && char.IsAsciiDigit(tag[end]))
        {
            end++;
        }

        return end == 0 ? null : tag[..end];
    }

    /// <summary>
    /// Splits a command line into words the way a POSIX shell would for plain words, single and
    /// double quotes and backslashes, without expanding anything.
    /// </summary>
    public static IReadOnlyList<string> SplitCommand(string command)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        var inWord = false;
        char? quote = null;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote == '\'')
            {
                if (c == '\'')
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c == '\\' && i + 1 < command.Length && (quote is null || command[i + 1] is '"' or '\\' or '$' or '`'))
            {
                current.Append(command[++i]);
                inWord = true;
                continue;
            }

            if (quote == '"')
            {
                if (c == '"')
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '\'' or '"')
            {
                quote = c;
                inWord = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inWord)
                {
                    words.Add(current.ToString());
                    current.Clear();
                    inWord = false;
                }
            }
            else
            {
                current.Append(c);
                inWord = true;
            }
        }

        if (quote is not null)
        {
            throw new FormatException($"The command has an unclosed {quote} quote: {command}");
        }

        if (inWord)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    [GeneratedRegex("-{2,}")]
    private static partial Regex Dashes();

    [GeneratedRegex("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")]
    private static partial Regex AppName();
}
