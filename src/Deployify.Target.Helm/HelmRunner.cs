using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Helm;

/// <summary>Wraps the helm CLI. Every call carries the kubeconfig and context of the environment.</summary>
public sealed class HelmRunner(KubernetesTargetConfig kubernetes, HelmTargetConfig helm, ILogger logger, IProcessRunner? runner = null)
{
    private readonly IReadOnlyList<string> _contextArgs = BuildContextArgs(kubernetes);
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    /// <summary>True when helm is on PATH.</summary>
    public static Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => runner.IsAvailableAsync("helm", ["version", "--short"], ct: ct);

    /// <summary>The oldest helm-diff with <c>--three-way-merge</c>, which plan, diff and drift checks use.</summary>
    internal static readonly Version MinimumDiffPlugin = new(3, 3, 0);

    internal const string DiffPluginInstall = "helm plugin install https://github.com/databus23/helm-diff";

    /// <summary>
    /// Why the helm-diff plugin can't be used, or null when it can: not installed, or older than
    /// <see cref="MinimumDiffPlugin"/>. A version it doesn't print in a form this reads is taken as fine;
    /// <c>helm diff</c> itself says so if it isn't. Asks helm only, never the cluster.
    /// </summary>
    public static async Task<string?> DiffPluginProblemAsync(IProcessRunner runner, CancellationToken ct = default)
    {
        var result = await runner.RunAsync(new ProcessSpec("helm", ["diff", "version"]) { LogTag = "helm" }, ct);
        if (!result.Ok)
        {
            return $"the helm-diff plugin ({MinimumDiffPlugin} or later), to compare charts with the cluster: {DiffPluginInstall}";
        }

        return ParsePluginVersion(result.Stdout) is { } version && version < MinimumDiffPlugin
            ? $"helm-diff {MinimumDiffPlugin} or later, for --three-way-merge (this is {version}): helm plugin update diff"
            : null;
    }

    /// <summary>Reads <c>3.9.4</c> or <c>v3.9.4</c> from <c>helm diff version</c>; null when it isn't there.</summary>
    internal static Version? ParsePluginVersion(string output)
    {
        var match = System.Text.RegularExpressions.Regex.Match(output, @"\bv?(\d+)\.(\d+)\.(\d+)");
        return match.Success
            ? new Version(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>
    /// Installs the chart as <paramref name="release"/>, or upgrades the release when it exists.
    /// Output isn't logged, as an inline-secret chart's errors can quote the Secret. That keeps it out of
    /// the log only: a failure's output is returned as helm printed it, and the deploy puts it in its
    /// result, which goes to history, <c>--output json</c> and PR comments.
    /// </summary>
    public async Task<ProcessResult> UpgradeInstallAsync(string release, string chartDirectory, string namespaceName, CancellationToken ct = default)
    {
        List<string> args =
        [
            "upgrade", "--install", release, chartDirectory, "--namespace", namespaceName,
            "--history-max", helm.HistoryMax.ToString(CultureInfo.InvariantCulture)
        ];
        if (helm.Wait)
        {
            args.AddRange(["--wait", "--timeout", helm.Timeout]);
        }

        return await RunAsync(args, ct, sensitive: true);
    }

    /// <summary>The release's latest revision and status, or null when there is no such release.</summary>
    public async Task<HelmRelease?> StatusAsync(string release, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(["status", release, "--namespace", namespaceName, "--output", "json"], ct, sensitive: true);
        if (!result.Ok)
        {
            if (IsNotFound(result.Stderr))
            {
                return null;
            }

            throw new InvalidOperationException($"helm could not read release {namespaceName}/{release}: {result.ErrorOrOutput.Trim()}");
        }

        using var doc = JsonDocument.Parse(result.Stdout);
        var root = doc.RootElement;
        var status = root.TryGetProperty("info", out var info) && info.TryGetProperty("status", out var s) ? s.GetString() : null;
        return new HelmRelease(
            release, namespaceName,
            root.TryGetProperty("version", out var v) && v.TryGetInt32(out var revision) ? revision : 0,
            status ?? "unknown");
    }

    /// <summary>
    /// Every release in <paramref name="namespaceName"/>, in any state. Throws when helm can't list them.
    /// One namespace at a time: Helm keeps releases as Secrets, so listing every namespace's would need
    /// the right to list Secrets across the whole cluster.
    /// </summary>
    public async Task<IReadOnlyList<HelmRelease>> ListAsync(string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(["list", "--namespace", namespaceName, "--all", "--output", "json"], ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"helm could not list the releases in {namespaceName}: {result.ErrorOrOutput.Trim()}");
        }

        return ParseList(result.Stdout);
    }

    internal static IReadOnlyList<HelmRelease> ParseList(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. doc.RootElement.EnumerateArray().Select(r => new HelmRelease(
                Str(r, "name") ?? "",
                Str(r, "namespace") ?? "",
                int.TryParse(Str(r, "revision"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rev) ? rev : 0,
                Str(r, "status") ?? "unknown"))
        ];

        static string? Str(JsonElement e, string name)
            => e.TryGetProperty(name, out var p) ? p.ValueKind == JsonValueKind.Number ? p.GetRawText() : p.GetString() : null;
    }

    /// <summary>Rolls the release back to <paramref name="revision"/> (a new revision is recorded).</summary>
    public async Task RollbackAsync(string release, string namespaceName, int revision, CancellationToken ct = default)
    {
        var result = await RunAsync(
        [
            "rollback", release, revision.ToString(CultureInfo.InvariantCulture), "--namespace", namespaceName,
            "--history-max", helm.HistoryMax.ToString(CultureInfo.InvariantCulture)
        ], ct, sensitive: true);
        if (!result.Ok)
        {
            throw new InvalidOperationException(
                $"helm could not roll {namespaceName}/{release} back to revision {revision}: {result.ErrorOrOutput.Trim()}");
        }
    }

    /// <summary>The release's revisions, oldest first; empty when there is no such release.</summary>
    public async Task<IReadOnlyList<HelmRevision>> HistoryAsync(string release, string namespaceName, CancellationToken ct = default)
    {
        // Descriptions can carry a failed upgrade's error, which can quote an inline Secret.
        var result = await RunAsync(["history", release, "--namespace", namespaceName, "--output", "json"], ct, sensitive: true);
        if (!result.Ok)
        {
            if (IsNotFound(result.Stderr))
            {
                return [];
            }

            throw new InvalidOperationException($"helm could not read the history of {namespaceName}/{release}: {result.ErrorOrOutput.Trim()}");
        }

        return ParseHistory(result.Stdout);
    }

    internal static IReadOnlyList<HelmRevision> ParseHistory(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. doc.RootElement.EnumerateArray()
                .Select(r => new HelmRevision(
                    r.TryGetProperty("revision", out var v) && v.TryGetInt32(out var revision) ? revision : 0,
                    r.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "unknown",
                    r.TryGetProperty("updated", out var u) && u.ValueKind == JsonValueKind.String ? ParseTime(u.GetString()!) : null))
                .OrderBy(r => r.Revision)
        ];
    }

    /// <summary>
    /// Helm writes Go's RFC 3339 with up to nine fractional digits; .NET reads at most seven.
    /// </summary>
    internal static DateTimeOffset? ParseTime(string text)
    {
        var trimmed = System.Text.RegularExpressions.Regex.Replace(text, @"(\.\d{7})\d+", "$1");
        return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
    }

    /// <summary>Uninstalls the release. A release that isn't there is not an error.</summary>
    public async Task UninstallAsync(string release, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(["uninstall", release, "--namespace", namespaceName], ct);
        if (!result.Ok && !IsNotFound(result.Stderr))
        {
            throw new InvalidOperationException($"helm could not uninstall {namespaceName}/{release}: {result.ErrorOrOutput.Trim()}");
        }
    }

    /// <summary>
    /// Compares the chart with the release's objects in the cluster using the helm-diff plugin.
    /// Without the plugin the result is Failed, with how to install it. helm-diff hides Secret values.
    /// </summary>
    /// <remarks>
    /// <c>--three-way-merge</c> compares with the live objects, as <c>helm upgrade</c> will patch
    /// them, not with the manifest Helm stored for the release. Without it a <c>kubectl edit</c>,
    /// <c>scale</c> or <c>set image</c>, or an object deleted by hand, would never show: plan would
    /// call the service unchanged while the upgrade puts it back, and drift checks would never fire.
    /// What the server adds by itself (defaults, Helm's own labels, a <c>kubectl rollout restart</c>
    /// annotation) is left alone by the upgrade, so it isn't a difference either.
    /// <para>
    /// Only called for a release <c>helm list</c> found, so there is no <c>--allow-unreleased</c>: with it,
    /// a release uninstalled in the meantime would be diffed as a new install, and the service called
    /// changed, every object added. Without it helm-diff fails, and the service is unknown.
    /// </para>
    /// </remarks>
    public async Task<KubectlDiff> DiffAsync(string release, string chartDirectory, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(
        [
            "diff", "upgrade", release, chartDirectory, "--namespace", namespaceName,
            "--three-way-merge", "--detailed-exitcode", "--no-color"
        ], ct, sensitive: true);
        return result.ExitCode switch
        {
            0 => KubectlDiff.Same,
            2 => KubectlDiff.Different(result.Stdout.Trim()),
            _ => KubectlDiff.Failed(DescribeDiffFailure(result.ErrorOrOutput))
        };
    }

    internal static string DescribeDiffFailure(string output)
    {
        var message = output.Trim();
        if (message.Contains("unknown command \"diff\"", StringComparison.OrdinalIgnoreCase))
        {
            return "comparing needs the helm-diff plugin: helm plugin install https://github.com/databus23/helm-diff";
        }

        // The release went between helm list and helm diff (helm-diff first prints a banner about --allow-unreleased).
        if (message.Contains("release: not found", StringComparison.OrdinalIgnoreCase))
        {
            return "its release was removed while comparing; compare again";
        }

        // --three-way-merge came with helm-diff 3.3.0.
        if (message.Contains("unknown flag: --three-way-merge", StringComparison.OrdinalIgnoreCase))
        {
            return "comparing with the cluster needs helm-diff 3.3.0 or later: helm plugin update diff";
        }

        return message.Length == 0 ? "helm diff failed without an error message." : message.Split('\n')[0].Trim();
    }

    /// <summary>
    /// Renders the chart as <c>helm upgrade</c> would install it into <paramref name="namespaceName"/>
    /// (<c>helm template</c>, which contacts no cluster). Returns the objects' YAML, or throws with helm's
    /// error. Neither is logged: an inline-secret chart renders the Secret's values.
    /// </summary>
    public async Task<string> TemplateAsync(string release, string chartDirectory, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(["template", release, chartDirectory, "--namespace", namespaceName], ct, sensitive: true);
        return result.Ok
            ? result.Stdout
            : throw new InvalidOperationException($"helm template failed: {result.ErrorOrOutput.Trim()}");
    }

    /// <summary>Runs <c>helm lint</c>; returns its error lines (none when the chart is fine).</summary>
    public async Task<IReadOnlyList<string>> LintAsync(string chartDirectory, CancellationToken ct = default)
    {
        var result = await RunAsync(["lint", chartDirectory], ct, sensitive: true);
        if (result.Ok)
        {
            return [];
        }

        var errors = (result.Stdout + "\n" + result.Stderr)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Contains("[ERROR]", StringComparison.Ordinal) || l.StartsWith("Error:", StringComparison.Ordinal))
            .ToList();
        return errors.Count > 0 ? errors : [result.ErrorOrOutput.Trim()];
    }

    /// <summary>
    /// True when helm said the release doesn't exist: Helm's <c>release: not found</c>, which status, history
    /// and uninstall all end with. Not any "not found": a kubeconfig whose login plugin isn't installed fails
    /// with <c>executable file not found in $PATH</c>, and reading that as "no release" would make a rollback
    /// uninstall a release that is there.
    /// </summary>
    internal static bool IsNotFound(string stderr)
        => stderr.Contains("release: not found", StringComparison.OrdinalIgnoreCase);

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, CancellationToken ct, bool sensitive = false)
        => _runner.RunAsync(new ProcessSpec("helm", [.. _contextArgs, .. args])
        {
            Log = sensitive ? null : logger,
            LogTag = "helm",
            Sensitive = sensitive
        }, ct);

    private static IReadOnlyList<string> BuildContextArgs(KubernetesTargetConfig cfg)
    {
        var parts = new List<string>();
        if (cfg.KubeConfigPath is not null)
        {
            parts.AddRange(["--kubeconfig", cfg.KubeConfigPath]);
        }

        if (cfg.Context is not null)
        {
            parts.AddRange(["--kube-context", cfg.Context]);
        }

        return parts;
    }
}

/// <summary>A Helm release: its latest revision and that revision's status (deployed, failed, …).</summary>
public sealed record HelmRelease(string Name, string Namespace, int Revision, string Status)
{
    /// <summary>
    /// An install, upgrade or rollback started and hasn't finished: <c>pending-install</c>,
    /// <c>pending-upgrade</c> or <c>pending-rollback</c>. Helm refuses every other operation on the
    /// release until it ends, and one that was killed never ends.
    /// </summary>
    public bool IsPending => HelmRevision.IsPendingStatus(Status);
}

/// <summary>One entry of <c>helm history</c>: a revision, its status and when it was last changed.</summary>
public sealed record HelmRevision(int Revision, string Status, DateTimeOffset? Updated)
{
    public bool IsPending => IsPendingStatus(Status);

    internal static bool IsPendingStatus(string status) => status.StartsWith("pending-", StringComparison.OrdinalIgnoreCase);
}
