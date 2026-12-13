using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Deployify.Core.Models;

namespace Deployify.Core.Deployments;

/// <summary>
/// Fingerprints of what a deploy or a promotion will do, so a run can be held to what was
/// previewed: <c>plan</c> and <c>promote --dry-run</c> report one, and <c>apply</c> and
/// <c>promote</c> with <c>--expect-fingerprint</c> refuse to start when theirs differs. The control
/// plane uses this so an approved request deploys what its approvers saw.
/// </summary>
/// <remarks>
/// A fingerprint covers the inputs, not the live state: approvers approve what is deployed, and a
/// resource changed by hand is put back either way. Each is a SHA-256, as 64 lowercase hex digits.
/// </remarks>
public static partial class DeploymentFingerprint
{
    // Bump when what goes into a fingerprint changes, so old and new never match by accident.
    private const string ApplyScheme = "deployify-apply/1";
    private const string PromoteScheme = "deployify-promote/1";
    private const string RollbackScheme = "deployify-rollback/1";

    private static readonly JsonSerializerOptions s_json = new()
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>
    /// What <c>apply</c> deploys: the AppHost's manifest, the environment's settings (with its base
    /// environments merged in), the Deployify version and the plugin lock file. Image digests are
    /// left out: <c>promote</c> records them between preview and run, and its own fingerprint
    /// covers them (see <see cref="ForPromote"/>).
    /// </summary>
    /// <param name="pluginLock">The plugin lock file's contents, or null when the project has none.</param>
    public static string ForApply(AspireManifest manifest, EnvironmentConfig config, string deployifyVersion, string? pluginLock)
        => Hash(
            ApplyScheme,
            deployifyVersion,
            JsonSerializer.Serialize(manifest, s_json),
            JsonSerializer.Serialize(config, s_json), // PublishedImages and run-time state are [JsonIgnore]d
            pluginLock?.ReplaceLineEndings("\n") ?? "");

    /// <summary>What <c>promote</c> copies and records: each image, from where to where, by digest.</summary>
    public static string ForPromote(IEnumerable<PromotedImage> images)
        => Hash([
            PromoteScheme,
            .. images
                .OrderBy(i => i.Service, StringComparer.Ordinal)
                .Select(i => $"{i.Service}\t{i.SourceRepository}:{i.SourceTag}\t{i.TargetRepository}:{i.TargetTag}\t{i.Digest}")
        ]);

    /// <summary>
    /// What <c>rollback</c> undoes: the rollout, each service it restores (to a revision, or out of
    /// service when <c>Revision</c> is null), and the newer rollouts whose changes are undone with it.
    /// </summary>
    public static string ForRollback(string rolloutId, IEnumerable<(string Service, string? Revision)> restores,
        IEnumerable<string> newerRollouts)
        => Hash([
            RollbackScheme,
            rolloutId,
            .. restores.OrderBy(r => r.Service, StringComparer.Ordinal).Select(r => $"{r.Service}\t{r.Revision ?? "-"}"),
            "newer:",
            .. newerRollouts.Order(StringComparer.Ordinal)
        ]);

    /// <summary>An image as <see cref="ForPromote"/> sees it.</summary>
    public sealed record PromotedImage(string Service, string SourceRepository, string SourceTag,
        string TargetRepository, string TargetTag, string? Digest);

    /// <summary>True for a value shaped like a fingerprint: 64 lowercase hex digits.</summary>
    public static bool IsFingerprint(string? value) => value is not null && Shape().IsMatch(value);

    /// <summary>
    /// Null when <paramref name="actual"/> is <paramref name="expected"/>, else why the run must stop.
    /// <paramref name="what"/> names what was fingerprinted, for the message.
    /// </summary>
    public static string? Mismatch(string expected, string actual, string what)
        => string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{what} changed since it was previewed (fingerprint {Short(actual)}, expected {Short(expected)}), so nothing was done. " +
              "Preview it again and get it approved again.";

    private static string Short(string fingerprint) => fingerprint.Length > 12 ? fingerprint[..12] : fingerprint;

    /// <summary>SHA-256 over the parts, each prefixed with its length so no two lists of parts hash alike.</summary>
    private static string Hash(params IEnumerable<string> parts)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            sha.AppendData(Encoding.ASCII.GetBytes($"{bytes.Length}:"));
            sha.AppendData(bytes);
        }

        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Shape();
}
