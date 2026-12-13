using System.IO;
using Deployify.Core.Deployments;
using Deployify.Core.Models;
using Deployify.Plugins;
using Deployify.SelfUpdate;

namespace Deployify.Commands;

/// <summary>The fingerprints plan, apply and promote report and check (see <see cref="DeploymentFingerprint"/>).</summary>
internal static class Fingerprints
{
    /// <summary>What apply would deploy for <paramref name="resolved"/>'s environment from <paramref name="manifest"/>.</summary>
    public static string ForApply(ResolvedContext resolved, AspireManifest manifest)
    {
        var lockPath = PluginLockFile.PathFor(resolved.Directory);
        return DeploymentFingerprint.ForApply(manifest, resolved.Config, CliVersion.Current,
            File.Exists(lockPath) ? File.ReadAllText(lockPath) : null);
    }

    /// <summary>
    /// True (after saying why) when <paramref name="expected"/> is set and isn't
    /// <paramref name="actual"/>, or isn't a fingerprint at all.
    /// </summary>
    public static bool Blocks(string? expected, string actual, string what)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        if (!DeploymentFingerprint.IsFingerprint(expected.Trim().ToLowerInvariant()))
        {
            ConsoleDeploymentReporter.Instance.Error(
                $"--expect-fingerprint '{expected}' isn't a fingerprint (64 hex digits, as 'plan --output json' reports it).");
            return true;
        }

        if (DeploymentFingerprint.Mismatch(expected.Trim(), actual, what) is { } problem)
        {
            ConsoleDeploymentReporter.Instance.Error(problem);
            return true;
        }

        return false;
    }
}
