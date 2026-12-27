using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Thin wrapper over the Kubernetes HTTP API.
/// Used as fallback when kubectl is unavailable.
/// Reads credentials from the kubeconfig or in-cluster service account.
/// </summary>
public sealed class KubernetesApiClient : IDisposable, IKubernetesSecretClient
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    /// <summary>Creates a client, reading the service account credentials asynchronously.</summary>
    public static async Task<KubernetesApiClient> CreateAsync(
        KubernetesTargetConfig config, ILogger logger, CancellationToken ct = default)
    {
        var (server, token, caCert) = await ResolveCredentialsAsync(config, ct);
        return new KubernetesApiClient(server, token, caCert, logger);
    }

    /// <summary>A client of <paramref name="server"/> that sends its requests through <paramref name="handler"/>; for tests.</summary>
    internal static KubernetesApiClient Create(string server, HttpMessageHandler handler, ILogger logger)
        => new(server, null, handler, logger);

    private KubernetesApiClient(string server, string? token, string? caCert, ILogger logger)
        : this(server, token, TrustingOnly(caCert), logger)
    {
    }

    private KubernetesApiClient(string server, string? token, HttpMessageHandler handler, ILogger logger)
    {
        _logger = logger;
        _http = new HttpClient(handler) { BaseAddress = new Uri(server.TrimEnd('/') + "/") };
        if (!string.IsNullOrWhiteSpace(token))
        {
            _http.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }
    }

    /// <summary>A handler that trusts the system's roots and, when given, exactly the cluster CA <paramref name="caCert"/>.</summary>
    private static HttpClientHandler TrustingOnly(string? caCert)
    {
        var handler = new HttpClientHandler();
        if (caCert is not null)
        {
            // Trust exactly the cluster CA: build the chain against it instead of the
            // system store, and require the chain to end in that certificate.
            var ca = System.Security.Cryptography.X509Certificates.X509Certificate2.CreateFromPem(caCert);
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is null)
                {
                    return false;
                }

                if (errors == System.Net.Security.SslPolicyErrors.None)
                {
                    return true;
                }

                if ((errors & System.Net.Security.SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    return false;
                }

                using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
                chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(ca);
                chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                return chain.Build(cert);
            };
        }

        return handler;
    }

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("api/v1", ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Kubernetes API ping failed.");
            return false;
        }
    }

    /// <summary>
    /// Server-side applies one object (as Deployify's field manager, forcing conflicts). An error
    /// carries the API's status message, never the body, which can echo a Secret.
    /// </summary>
    /// <summary>
    /// True when the cluster serves <paramref name="groupVersion"/> (e.g. <c>route.openshift.io/v1</c>),
    /// false when it doesn't, as <see cref="KubectlRunner.ServesApiAsync"/> answers with kubectl.
    /// Throws when the API can't be asked (unreachable, or the answer is neither yes nor no).
    /// </summary>
    public async Task<bool> ServesApiAsync(string groupVersion, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync($"apis/{groupVersion}", ct);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"The Kubernetes API could not be asked for {groupVersion}: {ex.Message}", ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            return response.StatusCode == System.Net.HttpStatusCode.NotFound
                ? false
                : throw new InvalidOperationException(
                    $"The Kubernetes API could not be asked for {groupVersion}: HTTP {(int)response.StatusCode}");
        }
    }

    public async Task<(bool Ok, string? Error)> ApplyAsync(
        string resourceKind,
        string apiVersion,
        string namespaceName,
        string resourceName,
        string jsonBody,
        CancellationToken ct = default)
    {
        // Use server-side apply (PATCH with application/apply-patch+yaml)
        var group = apiVersion.Contains('/') ? apiVersion.Split('/')[0] : string.Empty;
        var version = apiVersion.Contains('/') ? apiVersion.Split('/')[1] : apiVersion;

        // A Namespace isn't inside one: under /namespaces/{ns}/ its URL doesn't exist.
        var url = BuildResourceUrl(group, version, resourceKind, IsClusterScoped(resourceKind) ? "" : namespaceName, resourceName);

        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/apply-patch+yaml");
        using var resp = await _http.PatchAsync(
            $"{url}?fieldManager=deployify&force=true", content, ct);

        if (resp.IsSuccessStatusCode)
        {
            return (true, null);
        }

        // The body can echo the object sent, a Secret's values included: pass on the API's own
        // message, never the body, and for a Secret not even that.
        var error = $"{resourceKind} {resourceName}: HTTP {(int)resp.StatusCode}";
        if (!resourceKind.Equals("Secret", StringComparison.OrdinalIgnoreCase) &&
            StatusMessage(await resp.Content.ReadAsStringAsync(ct)) is { } message)
        {
            error += $": {message}";
        }

        _logger.LogError("Kubernetes API error: {Error}", error);
        return (false, error);
    }

    /// <summary>The kinds Deployify writes that don't live in a namespace.</summary>
    internal static bool IsClusterScoped(string kind) => kind.Equals("Namespace", StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>message</c> of a Kubernetes <c>Status</c> body, or null when it isn't one.</summary>
    internal static string? StatusMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object &&
                   doc.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String &&
                   kind.GetString() == "Status" &&
                   doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The service namespaces of the environment with <paramref name="prefix"/>: see
    /// <see cref="KubernetesNamespaces.Owns"/>. Throws when the API can't be asked, as kubectl does:
    /// an empty list would make every service look new.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetOwnedNamespacesAsync(
        string prefix, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(
            "api/v1/namespaces?labelSelector=" + Uri.EscapeDataString(KubectlRunner.ManagedBySelector), ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not list namespaces: HTTP {(int)resp.StatusCode}");
        }

        return KubernetesNamespaces.Owned(await resp.Content.ReadAsStringAsync(ct), prefix);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>?> GetNamespaceLabelsAsync(string name, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync($"api/v1/namespaces/{Uri.EscapeDataString(name)}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not read namespace {name}: HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return KubernetesNamespaces.LabelsOf(doc.RootElement);
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, SensitiveValue>?> GetSecretDataAsync(
        string namespaceName, string name, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(BuildResourceUrl("", "v1", "Secret", namespaceName, name), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            // The body of a failed request doesn't hold secret data, but don't log it anyway.
            throw new InvalidOperationException($"Could not read secret {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }

        return KubernetesSecretManifest.ReadData(await resp.Content.ReadAsStringAsync(ct));
    }

    /// <inheritdoc />
    public async Task<KubernetesSecretShape?> GetSecretShapeAsync(string namespaceName, string name, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(BuildResourceUrl("", "v1", "Secret", namespaceName, name), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not read secret {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }

        return KubernetesSecretManifest.ReadShape(await resp.Content.ReadAsStringAsync(ct));
    }

    /// <inheritdoc />
    public async Task PatchSecretAsync(string namespaceName, string name, string mergePatch, CancellationToken ct = default)
    {
        using var content = new StringContent(mergePatch, Encoding.UTF8, "application/merge-patch+json");
        using var resp = await _http.PatchAsync(BuildResourceUrl("", "v1", "Secret", namespaceName, name), content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not patch secret {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>?> GetLabelsAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        var group = kind.Equals("deployment", StringComparison.OrdinalIgnoreCase) ? "apps" : "";
        using var resp = await _http.GetAsync(BuildResourceUrl(group, "v1", kind, namespaceName, name), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Kubernetes API: could not read {kind} {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return KubernetesNamespaces.LabelsOf(doc.RootElement);
    }

    public async Task<Dictionary<string, string>?> GetConfigMapDataAsync(string namespaceName, string name, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(BuildResourceUrl("", "v1", "configmap", namespaceName, name), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Kubernetes API: could not read configmap {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("data", out var el) && el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                data[p.Name] = p.Value.GetString() ?? "";
            }
        }

        return data;
    }

    /// <inheritdoc />
    public async Task<string?> GetResourceVersionAsync(string kind, string namespaceName, string name, CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync(BuildResourceUrl("", "v1", kind, namespaceName, name), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!resp.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not read {kind} {namespaceName}/{name}: HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("metadata").GetProperty("resourceVersion").GetString();
    }

    /// <inheritdoc />
    public async Task<string> ServerSideApplyAsync(string json, CancellationToken ct = default)
    {
        using var obj = JsonDocument.Parse(json);
        var root = obj.RootElement;
        var meta = root.GetProperty("metadata");
        var apiVersion = root.GetProperty("apiVersion").GetString()!;
        var group = apiVersion.Contains('/') ? apiVersion.Split('/')[0] : string.Empty;
        var version = apiVersion.Contains('/') ? apiVersion.Split('/')[1] : apiVersion;
        var ns = meta.TryGetProperty("namespace", out var n) ? n.GetString() ?? "" : "";
        var url = BuildResourceUrl(group, version, root.GetProperty("kind").GetString()!, ns, meta.GetProperty("name").GetString()!);

        using var content = new StringContent(json, Encoding.UTF8, "application/apply-patch+yaml");
        using var resp = await _http.PatchAsync($"{url}?fieldManager=deployify&force=true", content, ct);
        if (!resp.IsSuccessStatusCode)
        {
            // Error bodies can echo the submitted object, which may be a Secret: report the status only.
            throw new InvalidOperationException($"Kubernetes API apply failed: HTTP {(int)resp.StatusCode}");
        }

        using var result = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return result.RootElement.GetProperty("metadata").GetProperty("resourceVersion").GetString() ?? "";
    }

    public void Dispose() => _http.Dispose();

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string BuildResourceUrl(
        string group, string version, string kind, string namespaceName, string name)
    {
        var kindPlural = PluralizeKind(kind);
        var apiBase = string.IsNullOrEmpty(group) ? $"api/{version}" : $"apis/{group}/{version}";
        return string.IsNullOrEmpty(namespaceName)
            ? $"{apiBase}/{kindPlural}/{name}"
            : $"{apiBase}/namespaces/{namespaceName}/{kindPlural}/{name}";
    }

    private static string PluralizeKind(string kind) => kind.ToLowerInvariant() switch
    {
        "namespace" => "namespaces",
        "deployment" => "deployments",
        "service" => "services",
        "configmap" => "configmaps",
        "ingress" => "ingresses",
        "persistentvolumeclaim" => "persistentvolumeclaims",
        "secretproviderclass" => "secretproviderclasses",
        _ => kind.ToLowerInvariant() + "s"
    };

    /// <summary>
    /// The API fallback only runs inside a cluster, with the pod's service account.
    /// Outside a cluster kubectl is required: a kubeconfig can hold many contexts, client
    /// certificates and exec credential plugins, and guessing at those risks deploying to
    /// the wrong cluster.
    /// </summary>
    private static async Task<(string Server, string? Token, string? CaCert)> ResolveCredentialsAsync(
        KubernetesTargetConfig config, CancellationToken ct)
    {
        const string tokenPath = "/var/run/secrets/kubernetes.io/serviceaccount/token";
        const string caCertPath = "/var/run/secrets/kubernetes.io/serviceaccount/ca.crt";

        // A context or kubeconfig names a cluster, possibly not the one this pod runs in (a CI runner
        // in a tools cluster deploying to production, say). Only kubectl reads them, so without
        // kubectl Deployify stops rather than deploy to the pod's own cluster instead.
        if (config.Context is not null || config.KubeConfigPath is not null)
        {
            throw new InvalidOperationException(
                "kubectl was not found on PATH, and kubernetes." + (config.Context is not null ? "context" : "kubeConfigPath") +
                " names a cluster only kubectl can reach. Install kubectl, or leave both settings out to deploy to the " +
                "cluster Deployify runs in, with its service account.");
        }

        if (File.Exists(tokenPath) && File.Exists(caCertPath))
        {
            var host = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST") ?? "kubernetes.default.svc";
            var port = Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_PORT") ?? "443";
            var token = await File.ReadAllTextAsync(tokenPath, ct);
            var caCert = await File.ReadAllTextAsync(caCertPath, ct);
            return ($"https://{host}:{port}", token.Trim(), caCert);
        }

        throw new InvalidOperationException(
            "kubectl was not found on PATH. Install kubectl (it reads your kubeconfig" +
            (config.Context is null ? "" : $" and context '{config.Context}'") +
            "), or run deployify inside the cluster with a service account.");
    }
}
