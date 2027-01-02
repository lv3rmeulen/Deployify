using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Deployify.Target.Compose;

/// <summary>
/// The Docker Compose CLI Deployify runs: the <c>docker compose</c> plugin, or a standalone <c>docker-compose</c>,
/// with its version when it could be read.
/// </summary>
/// <param name="FileName"><c>docker</c> for the plugin, else <c>docker-compose</c>.</param>
/// <param name="IsPlugin">True for <c>docker compose</c>.</param>
/// <param name="Version">From <c>version --short</c>; null when it couldn't be read.</param>
public sealed partial record ComposeCli(string FileName, bool IsPlugin, Version? Version)
{
    /// <summary><c>up --dry-run</c>, which plan and diff use.</summary>
    public static readonly Version DryRunVersion = new(2, 18, 0);

    /// <summary><c>!override</c>, which a rollback's override file uses.</summary>
    public static readonly Version OverrideVersion = new(2, 24, 4);

    /// <summary>Compose v1, the Python <c>docker-compose</c>, end of life since 2023.</summary>
    public bool IsV1 => Version is { Major: 1 };

    public string Description
        => (IsPlugin ? "docker compose (plugin)" : "docker-compose (standalone)") + (Version is null ? "" : $" {Version}");

    /// <summary>
    /// What this CLI can't do that Deployify relies on. Compose v1 is deprecated: it still runs for now,
    /// with a warning, and support for it goes away in a later release.
    /// </summary>
    public IEnumerable<string> Warnings()
    {
        if (IsV1)
        {
            yield return $"Docker Compose v1 ({Version}) is deprecated: it reached its end of life in 2023, and support for it goes " +
                         $"away in a later release. It has no 'up --dry-run', so plan can't tell what changes, and a rollback " +
                         $"fails. Install the Docker Compose plugin, {OverrideVersion} or later.";
            yield break;
        }

        if (Version is { } v && v < OverrideVersion)
        {
            yield return v < DryRunVersion
                ? $"Docker Compose {v} has no 'up --dry-run' (needs {DryRunVersion}), so plan can't tell what changes, and a " +
                  $"rollback fails (needs {OverrideVersion}). Update Docker Compose."
                : $"Docker Compose {v} can't run a rollback that restores a service's environment (needs {OverrideVersion}). " +
                  "Update Docker Compose.";
        }
    }

    [GeneratedRegex(@"(\d+)\.(\d+)(?:\.(\d+))?")]
    private static partial Regex VersionPattern();

    /// <summary>The version in <c>version --short</c> output ("2.32.4", "v2.32.4", "1.29.2"), or null.</summary>
    public static Version? ParseVersion(string output)
        => VersionPattern().Match(output) is { Success: true } m
            ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0)
            : null;
}
