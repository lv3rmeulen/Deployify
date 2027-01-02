using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Wraps kubectl CLI calls: how Deployify talks to the cluster. Only when kubectl isn't installed and
/// Deployify runs inside a cluster does <see cref="KubernetesApiClient"/> apply instead.
/// </summary>
public sealed class KubectlRunner(KubernetesTargetConfig config, ILogger logger, IProcessRunner? runner = null)
    : IKubernetesSecretClient
{
    private readonly IReadOnlyList<string> _contextArgs = BuildContextArgs(config);
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    /// <summary>Label every generated resource carries; used to find our namespaces.</summary>
    public const string ManagedBySelector = "app.kubernetes.io/managed-by=deployify";

    /// <summary>Returns true if kubectl is available on PATH.</summary>
    public static Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => IsAvailableAsync(ProcessRunner.Default, ct);

    /// <summary>Returns true if kubectl is available on PATH.</summary>
    public static Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => runner.IsAvailableAsync("kubectl", ["version", "--client", "--output=json"], ct: ct);

    /// <summary>Checks connectivity to the configured cluster.</summary>
    public async Task<(bool Ok, string? Error)> PingAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "cluster-info");
        return result.ExitCode == 0 ? (true, null) : (false, result.Stderr.Trim());
    }

    /// <summary>
    /// True when the cluster serves <paramref name="groupVersion"/> (e.g. <c>route.openshift.io/v1</c>),
    /// false when it doesn't. Throws when kubectl can't reach the cluster at all.
    /// </summary>
    public async Task<bool> ServesApiAsync(string groupVersion, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", "--raw", $"/apis/{groupVersion}");
        if (result.ExitCode == 0)
        {
            return true;
        }

        if (result.Stderr.Contains("NotFound", StringComparison.OrdinalIgnoreCase) ||
            result.Stderr.Contains("could not find the requested resource", StringComparison.OrdinalIgnoreCase) ||
            result.Stderr.Contains("404", StringComparison.Ordinal))
        {
            return false;
        }

        throw new InvalidOperationException($"kubectl could not ask the cluster for {groupVersion}: {result.Stderr.Trim()}");
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _servedApis = new(StringComparer.Ordinal);

    /// <summary><see cref="ServesApiAsync"/>, asked once per group version for this runner's lifetime.</summary>
    public async Task<bool> ServesApiCachedAsync(string groupVersion, CancellationToken ct = default)
    {
        if (_servedApis.TryGetValue(groupVersion, out var served))
        {
            return served;
        }

        served = await ServesApiAsync(groupVersion, ct);
        _servedApis[groupVersion] = served;
        return served;
    }

    /// <summary>
    /// The objects of <paramref name="kinds"/> (comma-separated) in a namespace that carry Deployify's label,
    /// or match <paramref name="selector"/> when given, as one <c>List</c>. Secrets come back with their
    /// data, so the output is never logged. Throws when kubectl can't ask the cluster.
    /// </summary>
    public async Task<string> GetManagedObjectsInNamespaceJsonAsync(
        string kinds, string namespaceName, CancellationToken ct = default, string? selector = null)
    {
        var result = await RunQuietAsync(null, ct, "get", kinds, "-n", namespaceName, "-l", selector ?? ManagedBySelector, "-o", "json");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not list Deployify's objects in {namespaceName}: {result.Stderr.Trim()}");
        }

        return result.Stdout;
    }

    /// <summary>Applies a YAML file. Returns (success, output).</summary>
    public async Task<(bool Ok, string Output)> ApplyFileAsync(string yamlPath, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "apply", "-f", yamlPath);
        return (result.ExitCode == 0, result.ExitCode == 0 ? result.Stdout : result.Stderr);
    }

    /// <summary>
    /// Applies all YAML files in a directory. The namespace file goes first: applying a
    /// directory in one call sends files alphabetically, so on an empty cluster the
    /// ConfigMap and Deployment would be rejected because their namespace doesn't exist yet.
    /// With <paramref name="secretStep"/>, secret.yaml is left out and that step applies the Secret
    /// instead, server-side, after the namespace and before everything that reads it.
    /// </summary>
    public async Task<(bool Ok, string Output)> ApplyDirectoryAsync(
        string directory, CancellationToken ct = default, Func<CancellationToken, Task>? secretStep = null)
    {
        var output = new StringBuilder();
        var nsFile = Path.Combine(directory, "namespace.yaml");
        if (File.Exists(nsFile))
        {
            var ns = await RunAsync(ct, "apply", "-f", nsFile);
            if (ns.ExitCode != 0)
            {
                return (false, ns.Stderr);
            }

            output.Append(ns.Stdout);
        }

        if (secretStep is not null)
        {
            if (await RunSecretStepAsync(secretStep, ct) is { } error)
            {
                return (false, error);
            }

            var files = ManifestFiles(directory)
                .Where(f => f != nsFile && Path.GetFileName(f) != KubernetesManifestGenerator.SecretFileName)
                .ToList();
            if (files.Count == 0)
            {
                return (true, output.ToString());
            }

            var applied = await RunAsync(ct, ["apply", .. files.SelectMany(f => new[] { "-f", f })]);
            output.Append(applied.ExitCode == 0 ? applied.Stdout : applied.Stderr);
            return (applied.ExitCode == 0, output.ToString());
        }

        var result = await RunAsync(ct, "apply", "-R", "-f", directory);
        output.Append(result.ExitCode == 0 ? result.Stdout : result.Stderr);
        return (result.ExitCode == 0, output.ToString());
    }

    /// <summary>
    /// The service namespaces of the environment with <paramref name="prefix"/>: see
    /// <see cref="KubernetesNamespaces.Owns"/>. Throws when kubectl can't reach the cluster.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetOwnedNamespacesAsync(
        string prefix, CancellationToken ct = default, bool includeDataOnly = false)
    {
        var result = await RunAsync(ct, "get", "namespaces", "-l", ManagedBySelector, "-o", "json");
        if (!result.Ok)
        {
            // Returning an empty list here would make every service look new.
            throw new InvalidOperationException($"kubectl could not list namespaces: {result.Stderr.Trim()}");
        }

        return KubernetesNamespaces.Owned(result.Stdout, prefix, includeDataOnly);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>?> GetNamespaceLabelsAsync(string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", "namespace", name, "-o", "json", "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not read namespace {name}: {result.Stderr.Trim()}");
        }

        if (string.IsNullOrWhiteSpace(result.Stdout))
        {
            return null;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(result.Stdout);
        return KubernetesNamespaces.LabelsOf(doc.RootElement);
    }

    /// <summary>Deletes a namespace (and everything in it).</summary>
    public async Task<bool> DeleteNamespaceAsync(string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "delete", "namespace", namespaceName, "--ignore-not-found");
        return result.ExitCode == 0;
    }

    /// <summary>
    /// Deletes a namespace and waits until it is gone (up to <paramref name="timeout"/>). Throws
    /// with kubectl's error when it can't; a namespace that doesn't exist is not an error.
    /// </summary>
    public async Task DeleteNamespaceOrThrowAsync(string namespaceName, TimeSpan timeout, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "delete", "namespace", namespaceName, "--ignore-not-found", "--wait=true",
            $"--timeout={(int)timeout.TotalSeconds}s");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not delete namespace {namespaceName}: {result.Stderr.Trim()}");
        }
    }

    /// <summary>Gets the current rollout status of a deployment.</summary>
    public async Task<string> GetRolloutStatusAsync(string deploymentName, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "rollout", "status", $"deployment/{deploymentName}", "-n", namespaceName, "--timeout=5s");
        return result.ExitCode == 0 ? result.Stdout.Trim() : result.Stderr.Trim();
    }

    /// <summary>
    /// Diffs a YAML file or directory against the live cluster. kubectl exits with 0 when
    /// nothing differs, 1 when something does, and higher when the diff itself failed.
    /// </summary>
    public Task<KubectlDiff> DiffFileAsync(string path, CancellationToken ct = default)
        => DiffAsync(Directory.Exists(path) ? ["diff", "-R", "-f", path] : ["diff", "-f", path], ct);

    /// <summary>Diffs the given files against the live cluster, as <see cref="DiffFileAsync"/> does.</summary>
    public Task<KubectlDiff> DiffFilesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
        => paths.Count == 0 ? Task.FromResult(KubectlDiff.Same) : DiffAsync(["diff", .. paths.SelectMany(p => new[] { "-f", p })], ct);

    private async Task<KubectlDiff> DiffAsync(string[] args, CancellationToken ct)
    {
        var result = await RunAsync(ct, args);
        return result.ExitCode switch
        {
            0 => KubectlDiff.Same,
            1 => KubectlDiff.Different(result.Stdout.Trim()),
            _ => KubectlDiff.Failed(DescribeDiffFailure(result.Stderr))
        };
    }

    /// <summary>
    /// kubectl diff shells out to a <c>diff</c> program, which Windows doesn't have unless
    /// Git's usr\bin is on PATH; say so instead of passing on Go's "executable file not found".
    /// </summary>
    internal static string DescribeDiffFailure(string stderr)
    {
        var message = stderr.Trim();
        if (message.Contains("executable file not found", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("diff", StringComparison.OrdinalIgnoreCase))
        {
            return "kubectl diff needs a 'diff' program on PATH. On Windows, add Git's usr\\bin folder to PATH " +
                   "or set KUBECTL_EXTERNAL_DIFF to a diff tool.";
        }

        return message.Length == 0 ? "kubectl diff failed without an error message." : message.Split('\n')[0].Trim();
    }

    /// <summary>
    /// Validates a YAML file with a server-side dry run. When the file's namespace doesn't exist
    /// yet (a first deploy: apply creates it before the rest), the server would reject every
    /// object in it, so <paramref name="namespaceExists"/> false dry-runs on the client instead,
    /// still checked against the cluster's schema.
    /// </summary>
    public async Task<IReadOnlyList<string>> ValidateFileAsync(string yamlPath, CancellationToken ct = default,
        bool namespaceExists = true)
    {
        var result = await RunAsync(ct, "apply", "-f", yamlPath,
            namespaceExists ? "--dry-run=server" : "--dry-run=client", "--validate=strict");
        if (result.Ok)
        {
            return [];
        }

        return ValidationErrors(result.ExitCode, result.Stderr);
    }

    /// <summary>
    /// As <see cref="ValidateFileAsync"/>, for YAML that isn't in a file (a rendered Helm chart). It goes in
    /// on stdin and nothing is logged, as it can hold a Secret's values.
    /// </summary>
    public async Task<IReadOnlyList<string>> ValidateYamlAsync(string yaml, CancellationToken ct = default,
        bool namespaceExists = true)
    {
        var result = await RunQuietAsync(yaml, ct, "apply", "-f", "-",
            namespaceExists ? "--dry-run=server" : "--dry-run=client", "--validate=strict");
        return result.Ok ? [] : ValidationErrors(result.ExitCode, result.Stderr);
    }

    /// <summary>
    /// What a failed dry run reports, never nothing: a failed dry run is an error even when its message
    /// doesn't say "error". The API server's own refusal reads <c>The Deployment "api" is invalid: …</c>,
    /// which keeping only lines with "error" in them used to drop, so the file passed. Warnings (such as
    /// a deprecated API) are left out when there is anything else.
    /// </summary>
    internal static IReadOnlyList<string> ValidationErrors(int exitCode, string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var errors = lines.Where(l => !l.StartsWith("Warning:", StringComparison.Ordinal)).ToList();
        if (errors.Count > 0)
        {
            return errors;
        }

        return lines.Length > 0
            ? lines
            : [$"kubectl apply --dry-run failed (exit code {exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}) without an error message."];
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, SensitiveValue>?> GetSecretDataAsync(
        string namespaceName, string name, CancellationToken ct = default)
    {
        // Output holds secret data: run without logging it.
        var result = await RunQuietAsync(null, ct, "get", "secret", name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"kubectl could not read secret {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(result.Stdout) ? null : KubernetesSecretManifest.ReadData(result.Stdout);
    }

    /// <inheritdoc />
    public async Task<string?> GetResourceVersionAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", kind, name, "-n", namespaceName, "--ignore-not-found",
            "-o", "jsonpath={.metadata.resourceVersion}");
        if (!result.Ok)
        {
            // Not "it doesn't exist": callers compare versions to decide whether pods must restart.
            throw new InvalidOperationException($"kubectl could not read {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(result.Stdout) ? null : result.Stdout.Trim();
    }

    /// <inheritdoc />
    public async Task<string> ServerSideApplyAsync(string json, CancellationToken ct = default)
    {
        // The object is sent on stdin, so a Secret never touches the disk. Server-side apply
        // also avoids the last-applied-configuration annotation, which would hold a second
        // copy of every value.
        var result = await RunQuietAsync(json, ct, "apply", "--server-side", "--field-manager=deployify",
            "--force-conflicts", "-f", "-", "-o", "jsonpath={.metadata.resourceVersion}");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"kubectl apply failed: {result.Stderr.Trim()}");
        }

        return result.Stdout.Trim();
    }

    /// <inheritdoc />
    public async Task<KubernetesSecretShape?> GetSecretShapeAsync(string namespaceName, string name, CancellationToken ct = default)
    {
        // The JSON holds the values: read it without logging it, and keep only the keys.
        var result = await RunQuietAsync(null, ct, "get", "secret", name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"kubectl could not read secret {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(result.Stdout) ? null : KubernetesSecretManifest.ReadShape(result.Stdout);
    }

    /// <inheritdoc />
    public async Task PatchSecretAsync(string namespaceName, string name, string mergePatch, CancellationToken ct = default)
    {
        var result = await RunQuietAsync(null, ct, "patch", "secret", name, "-n", namespaceName, "--type", "merge", "-p", mergePatch);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"kubectl could not patch secret {namespaceName}/{name}: {result.Stderr.Trim()}");
        }
    }

    /// <summary>
    /// Restarts a deployment's pods so they pick up changed secrets. Returns null, or why it couldn't.
    /// </summary>
    public async Task<string?> RolloutRestartAsync(string deploymentName, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "rollout", "restart", $"deployment/{deploymentName}", "-n", namespaceName);
        if (result.Ok)
        {
            return null;
        }

        var error = result.Stderr.Trim();
        return error.Length > 0
            ? error
            : $"kubectl exited with code {result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>As <see cref="RolloutRestartAsync"/>, but throws when it can't.</summary>
    public async Task RolloutRestartOrThrowAsync(string deploymentName, string namespaceName, CancellationToken ct = default)
    {
        if (await RolloutRestartAsync(deploymentName, namespaceName, ct) is { } reason)
        {
            throw new InvalidOperationException($"kubectl could not restart {namespaceName}/{deploymentName}: {reason}");
        }
    }

    // ── Rollout ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The deployment as JSON, or null when it (or its namespace) doesn't exist. Throws when
    /// kubectl can't ask the cluster, so "unreachable" is never taken for "new service".
    /// </summary>
    public async Task<string?> GetDeploymentJsonAsync(string name, string namespaceName, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", "deployment", name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not read deployment {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(result.Stdout) ? null : result.Stdout;
    }

    /// <summary>Rolls the deployment's pod template back to rollout revision <paramref name="revision"/>.</summary>
    public async Task RolloutUndoAsync(string name, string namespaceName, long revision, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "rollout", "undo", $"deployment/{name}", "-n", namespaceName,
            $"--to-revision={revision.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (!result.Ok)
        {
            throw new InvalidOperationException(
                $"kubectl could not roll {namespaceName}/{name} back to revision {revision}: {result.Stderr.Trim()}");
        }
    }

    public async Task ScaleDeploymentAsync(string name, string namespaceName, int replicas, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "scale", $"deployment/{name}", "-n", namespaceName,
            $"--replicas={replicas.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not scale {namespaceName}/{name}: {result.Stderr.Trim()}");
        }
    }

    // ── Canary and blue-green ────────────────────────────────────────────────

    /// <summary>Applies a manifest given as text (YAML or JSON), sent on stdin.</summary>
    public async Task ApplyTextAsync(string manifest, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(new ProcessSpec("kubectl", [.. _contextArgs, "apply", "-f", "-"]) { Stdin = manifest }, ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl apply failed: {result.Stderr.Trim()}");
        }
    }

    /// <summary>
    /// Applies the given files of a service's artifact directory, the namespace first. With
    /// <paramref name="secretStep"/>, secret.yaml is left out and that step applies the Secret instead,
    /// as <see cref="ApplyDirectoryAsync"/> does.
    /// </summary>
    public async Task<(bool Ok, string Output)> ApplyFilesAsync(
        IReadOnlyList<string> paths, CancellationToken ct = default, Func<CancellationToken, Task>? secretStep = null)
    {
        var output = new StringBuilder();
        var ordered = paths
            .Where(p => secretStep is null || Path.GetFileName(p) != KubernetesManifestGenerator.SecretFileName)
            .OrderBy(p => Path.GetFileName(p) == "namespace.yaml" ? 0 : 1)
            .ToList();
        foreach (var path in ordered)
        {
            if (secretStep is not null && Path.GetFileName(path) != "namespace.yaml")
            {
                if (await RunSecretStepAsync(secretStep, ct) is { } error)
                {
                    return (false, error);
                }

                secretStep = null;
            }

            var result = await RunAsync(ct, "apply", "-f", path);
            if (result.ExitCode != 0)
            {
                return (false, result.Stderr);
            }

            output.Append(result.Stdout);
        }

        // Nothing but the namespace: the Secret still goes in.
        if (secretStep is not null && await RunSecretStepAsync(secretStep, ct) is { } last)
        {
            return (false, last);
        }

        return (true, output.ToString());
    }

    /// <summary>The step's error message, or null when it succeeded.</summary>
    private static async Task<string?> RunSecretStepAsync(Func<CancellationToken, Task> step, CancellationToken ct)
    {
        try
        {
            await step(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    /// <summary>The files <c>kubectl apply -R -f</c> would read from a directory, in a stable order.</summary>
    internal static IEnumerable<string> ManifestFiles(string directory)
        => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f) is ".yaml" or ".yml" or ".json")
            .Order(StringComparer.Ordinal);

    /// <summary>A JSON merge patch (<c>kubectl patch --type merge</c>).</summary>
    public async Task PatchAsync(string kind, string namespaceName, string name, string mergePatch, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "patch", kind, name, "-n", namespaceName, "--type", "merge", "-p", mergePatch);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not patch {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }
    }

    /// <summary>One object as JSON, or null when it doesn't exist. Throws when the cluster can't be asked.</summary>
    public async Task<string?> GetJsonAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", kind, name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not read {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        return string.IsNullOrWhiteSpace(result.Stdout) ? null : result.Stdout;
    }

    /// <summary>Names of the objects of one kind matching a label selector.</summary>
    public async Task<IReadOnlyList<string>> ListNamesAsync(
        string kind, string namespaceName, string selector, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", kind, "-n", namespaceName, "-l", selector,
            "-o", "jsonpath={.items[*].metadata.name}");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not list {kind} in {namespaceName}: {result.Stderr.Trim()}");
        }

        return result.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Deletes the objects of <paramref name="kinds"/> (comma-separated) matching <paramref name="selector"/> in
    /// a namespace, and waits until they are gone (up to <paramref name="timeout"/>).
    /// </summary>
    public async Task DeleteBySelectorAsync(
        string kinds, string namespaceName, string selector, TimeSpan timeout, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "delete", kinds, "-n", namespaceName, "-l", selector, "--ignore-not-found", "--wait=true",
            $"--timeout={(int)timeout.TotalSeconds}s");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not delete {kinds} in {namespaceName}: {result.Stderr.Trim()}");
        }
    }

    public async Task DeleteAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "delete", kind, name, "-n", namespaceName, "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not delete {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }
    }

    /// <summary>The labels of the object of <paramref name="kind"/> named <paramref name="name"/>, or null when there is none.</summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetLabelsAsync(
        string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", kind, name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not read {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        if (string.IsNullOrWhiteSpace(result.Stdout))
        {
            return null;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(result.Stdout);
        return KubernetesNamespaces.LabelsOf(doc.RootElement);
    }

    /// <summary>A ConfigMap's data, or null when it doesn't exist.</summary>
    public async Task<Dictionary<string, string>?> GetConfigMapDataAsync(
        string namespaceName, string name, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "get", "configmap", name, "-n", namespaceName, "-o", "json", "--ignore-not-found");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not read configmap {namespaceName}/{name}: {result.Stderr.Trim()}");
        }

        if (string.IsNullOrWhiteSpace(result.Stdout))
        {
            return null;
        }

        using var doc = System.Text.Json.JsonDocument.Parse(result.Stdout);
        var data = new Dictionary<string, string>();
        if (doc.RootElement.TryGetProperty("data", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                data[p.Name] = p.Value.GetString() ?? "";
            }
        }

        return data;
    }

    // ── Resource server ───────────────────────────────────────────────────────

    /// <summary>
    /// What a Helm release's objects carry instead of <see cref="ManagedBySelector"/>: Helm sets
    /// <c>app.kubernetes.io/managed-by: Helm</c> on every object it installs, upgrades or rolls back. The
    /// namespaces stay Deployify's (they aren't in the chart), as do the pods (Helm leaves pod templates alone).
    /// </summary>
    public const string ManagedByDeployifyOrHelmSelector = "app.kubernetes.io/managed-by in (deployify,Helm)";

    /// <summary>
    /// Every namespace, Deployment, Service, Ingress (or Route) and ConfigMap Deployify manages, across all
    /// namespaces, as one <c>List</c> (each item carries its <c>kind</c>). Throws when kubectl
    /// can't ask the cluster. <paramref name="selector"/> replaces <see cref="ManagedBySelector"/>, for the
    /// Helm target; the caller keeps what is in the environment's own namespaces.
    /// </summary>
    public async Task<string> GetManagedObjectsJsonAsync(CancellationToken ct = default, string? selector = null)
    {
        // Routes only exist on OpenShift: asking another cluster for them fails the whole get.
        var kinds = config.Routes is { Enabled: true }
            ? "deployments,services,ingresses,routes,configmaps"
            : "deployments,services,ingresses,configmaps";
        if (config.Gateway is not null)
        {
            kinds += "," + KubernetesPruner.HttpRoutes;
        }

        // In a shared namespace (kubernetes.namespace) only that one: listing every namespace, and the
        // Namespace objects, needs rights the account there doesn't have.
        var result = config.SharedNamespace
            ? await RunAsync(ct, "get", kinds, "-n", config.Namespace!.Trim(), "-l", selector ?? ManagedBySelector, "-o", "json")
            : await RunAsync(ct, "get", "namespaces," + kinds, "--all-namespaces", "-l", selector ?? ManagedBySelector, "-o", "json");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not list Deployify's resources: {result.Stderr.Trim()}");
        }

        return result.Stdout;
    }

    /// <summary>
    /// Deployify's pods, in every namespace: their template carries the managed-by label. The
    /// caller keeps those in the environment's own namespaces. Pods of a Deployment applied by an
    /// earlier version don't have the label until the next apply replaces them.
    /// </summary>
    public async Task<string> GetManagedPodsJsonAsync(CancellationToken ct = default)
    {
        var result = config.SharedNamespace
            ? await RunAsync(ct, "get", "pods", "-n", config.Namespace!.Trim(), "-l", ManagedBySelector, "-o", "json")
            : await RunAsync(ct, "get", "pods", "--all-namespaces", "-l", ManagedBySelector, "-o", "json");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not list pods: {result.Stderr.Trim()}");
        }

        return result.Stdout;
    }

    /// <summary>
    /// <c>kubectl logs</c> of a pod (<paramref name="pod"/>) or of every pod with some labels
    /// (<paramref name="selector"/>), with timestamps, all containers, the last
    /// <paramref name="tail"/> lines, and with <paramref name="follow"/> new lines until cancelled.
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> StreamLogsAsync(
        string namespaceName, string? pod, string? selector, bool follow, int tail, CancellationToken ct = default)
    {
        var args = new List<string>(_contextArgs) { "logs", "-n", namespaceName };
        if (pod is not null)
        {
            args.Add(pod);
        }
        else
        {
            // Several pods: prefix each line with the pod it came from.
            args.AddRange(["-l", selector ?? throw new ArgumentNullException(nameof(selector)), "--prefix", "--max-log-requests=50"]);
        }

        // Without --ignore-errors, one container that has no logs yet (still being created) ends the others' too.
        args.AddRange(["--all-containers", "--timestamps", "--ignore-errors", $"--tail={tail.ToString(System.Globalization.CultureInfo.InvariantCulture)}"]);
        if (follow)
        {
            args.Add("--follow");
        }

        // Logs can hold anything an app prints: never copy them into Deployify's own log.
        return _runner.StreamAsync(new ProcessSpec("kubectl", args) { Sensitive = true }, ct);
    }

    /// <summary>
    /// <c>kubectl logs --follow</c> of one container of a pod, with timestamps, from the last
    /// <paramref name="tail"/> lines until the container ends, and with <paramref name="prefix"/> each line
    /// prefixed with its pod and container.
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> FollowContainerLogsAsync(
        string namespaceName, string pod, string container, bool prefix, int tail, CancellationToken ct = default)
    {
        var args = new List<string>(_contextArgs)
        {
            "logs", "-n", namespaceName, pod, "-c", container, "--timestamps",
            $"--tail={tail.ToString(System.Globalization.CultureInfo.InvariantCulture)}", "--follow"
        };
        if (prefix)
        {
            args.Add("--prefix");
        }

        // Logs can hold anything an app prints: never copy them into Deployify's own log.
        return _runner.StreamAsync(new ProcessSpec("kubectl", args) { Sensitive = true }, ct);
    }

    /// <summary>
    /// <c>kubectl logs</c> of every pod of a service (<c>-l app={service}</c>), all containers,
    /// each line prefixed with its pod and container and with its timestamp; the last
    /// <paramref name="tail"/> lines per container (all when null), only lines since
    /// <paramref name="since"/>, and with <paramref name="follow"/> new lines until cancelled.
    /// The pods' stdout and stderr both arrive on kubectl's stdout; its stderr is kubectl's own.
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> StreamServiceLogsAsync(
        string namespaceName, string service, int? tail, DateTimeOffset? since, bool follow, CancellationToken ct = default)
    {
        var args = new List<string>(_contextArgs)
        {
            "logs", "-n", namespaceName, "-l", $"app={service}", "--all-containers", "--prefix", "--timestamps",
            "--ignore-errors", "--max-log-requests=50",
            $"--tail={(tail ?? -1).ToString(System.Globalization.CultureInfo.InvariantCulture)}"
        };
        if (since is { } s)
        {
            args.Add($"--since-time={s.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)}");
        }

        if (follow)
        {
            args.Add("--follow");
        }

        // Logs can hold anything an app prints: never copy them into Deployify's own log.
        return _runner.StreamAsync(new ProcessSpec("kubectl", args) { Sensitive = true }, ct);
    }

    /// <summary>The pods of a Job run (label <c>job-name</c>), as one <c>List</c>. Throws when the cluster can't be asked.</summary>
    public async Task<string> GetJobPodsJsonAsync(string jobName, string namespaceName, CancellationToken ct = default)
    {
        // Not logged: a pod's spec lists its env values.
        var result = await RunQuietAsync(null, ct, "get", "pods", "-n", namespaceName, "-l", $"job-name={jobName}", "-o", "json");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not list the pods of Job {namespaceName}/{jobName}: {result.Stderr.Trim()}");
        }

        return result.Stdout;
    }

    /// <summary>
    /// The last <paramref name="tail"/> lines of a Job's pod output, or null when they can't be
    /// read (the pod never started, or is gone). Not logged: the output can hold anything.
    /// </summary>
    public async Task<string?> GetJobLogsAsync(string jobName, string namespaceName, int tail = 50, CancellationToken ct = default)
    {
        var result = await RunQuietAsync(null, ct, "logs", $"job/{jobName}", "-n", namespaceName, $"--tail={tail}");
        return result.Ok && !string.IsNullOrWhiteSpace(result.Stdout) ? result.Stdout : null;
    }

    /// <summary>Sets an annotation on an object, or removes it when <paramref name="value"/> is null.</summary>
    public async Task AnnotateAsync(string kind, string name, string namespaceName, string key, string? value, CancellationToken ct = default)
    {
        var result = await RunAsync(ct, "annotate", $"{kind}/{name}", "-n", namespaceName,
            value is null ? $"{key}-" : $"{key}={value}", "--overwrite");
        if (!result.Ok)
        {
            throw new InvalidOperationException($"kubectl could not annotate {kind} {namespaceName}/{name}: {result.Stderr.Trim()}");
        }
    }

    private Task<ProcessResult> RunAsync(CancellationToken ct, params string[] args)
        => _runner.RunAsync(new ProcessSpec("kubectl", [.. _contextArgs, .. args]) { Log = logger, LogTag = "kubectl" }, ct);

    /// <summary>For calls whose input or output holds secret data: nothing is logged.</summary>
    private Task<ProcessResult> RunQuietAsync(string? stdin, CancellationToken ct, params string[] args)
        => _runner.RunAsync(new ProcessSpec("kubectl", [.. _contextArgs, .. args]) { Stdin = stdin, Sensitive = true }, ct);

    private static IReadOnlyList<string> BuildContextArgs(KubernetesTargetConfig cfg)
    {
        var parts = new List<string>();
        if (cfg.KubeConfigPath is not null)
        {
            parts.AddRange(["--kubeconfig", cfg.KubeConfigPath]);
        }

        if (cfg.Context is not null)
        {
            parts.AddRange(["--context", cfg.Context]);
        }

        return parts;
    }
}

/// <summary>The outcome of <c>kubectl diff</c>: the same, different (with the diff), or unknown.</summary>
public sealed record KubectlDiff
{
    private KubectlDiff(KubectlDiffKind kind, string text) => (Kind, Text) = (kind, text);

    public KubectlDiffKind Kind { get; }

    /// <summary>The diff when different, the reason when failed, empty when the same.</summary>
    public string Text { get; }

    public static KubectlDiff Same { get; } = new(KubectlDiffKind.Same, "");

    public static KubectlDiff Different(string diff) => new(KubectlDiffKind.Different, diff);

    public static KubectlDiff Failed(string reason) => new(KubectlDiffKind.Failed, reason);
}

public enum KubectlDiffKind
{
    Same,
    Different,
    Failed
}
