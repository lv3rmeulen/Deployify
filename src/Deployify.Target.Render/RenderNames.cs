using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Deployify.Target.Render;

/// <summary>Names of Render resources and image references.</summary>
public static partial class RenderNames
{
    /// <summary>
    /// Lowercase letters, digits and '-': what Render turns a name into for the service's
    /// slug and hostnames, so a name made of these comes out recognizable.
    /// </summary>
    public static string Clean(string name)
    {
        var cleaned = new string([.. name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
        cleaned = Dashes().Replace(cleaned, "-").Trim('-');
        return cleaned.Length == 0 ? "x" : cleaned;
    }

    /// <summary>
    /// The image Render pulls: a reference with a registry host (Docker Hub images get
    /// <c>docker.io/</c>) and a tag or digest (<paramref name="defaultTag"/>, else <c>latest</c>).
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

    /// <summary>The registry host of an image path: <c>ghcr.io</c> for <c>ghcr.io/acme/api:1</c>.</summary>
    public static string RegistryHost(string imagePath) => imagePath.Split('/')[0].ToLowerInvariant();

    /// <summary>
    /// The registry type of a Render registry credential for a host, or null when Render has
    /// no credentials for that registry (it can still pull public images from it).
    /// </summary>
    public static string? CredentialRegistry(string host) => host switch
    {
        "docker.io" or "index.docker.io" or "registry-1.docker.io" => "DOCKER",
        "ghcr.io" => "GITHUB",
        "registry.gitlab.com" => "GITLAB",
        _ when host.EndsWith(".amazonaws.com", StringComparison.Ordinal) && host.Contains(".dkr.ecr.", StringComparison.Ordinal) => "AWS_ECR",
        _ when host.EndsWith("-docker.pkg.dev", StringComparison.Ordinal) => "GOOGLE_ARTIFACT",
        _ => null
    };

    /// <summary>Splits <c>name[:tag][@digest]</c>. A ':' before the last '/' is a registry port, not a tag.</summary>
    internal static (string Name, string? Tag, string? Digest) SplitImage(string image)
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

    [GeneratedRegex("-{2,}")]
    private static partial Regex Dashes();
}
