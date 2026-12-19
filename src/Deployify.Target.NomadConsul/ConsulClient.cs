using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Lightweight HTTP client for the Consul agent API.
/// Used to verify connectivity (ping) and to read services' health for the rollout's gate
/// (see <see cref="ConsulHealthGate"/>). Job submission goes through Nomad.
/// </summary>
public sealed class ConsulClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    /// <param name="handler">TLS settings (see <see cref="Deployify.Target.Nomad.ApiConnection.Handler"/>); none for plain HTTP.</param>
    public ConsulClient(string address, string? token, ILogger logger, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: true) { BaseAddress = new Uri(address.TrimEnd('/') + "/") };
        if (!string.IsNullOrWhiteSpace(token))
        {
            _http.DefaultRequestHeaders.Add("X-Consul-Token", token);
        }
    }

    /// <summary>
    /// Returns true when the Consul agent responds to /v1/agent/self.
    /// </summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            var resp = await _http.GetAsync("v1/agent/self", ct);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Consul ping failed.");
            return false;
        }
    }

    /// <summary>
    /// Returns the names of services currently registered in the Consul catalog.
    /// Uses /v1/catalog/services which returns a dict of service name → tags.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetRegisteredServiceNamesAsync(
        string? consulNamespace = null, CancellationToken ct = default)
    {
        try
        {
            var url = "v1/catalog/services";
            if (!string.IsNullOrWhiteSpace(consulNamespace))
            {
                url += $"?ns={Uri.EscapeDataString(consulNamespace)}";
            }

            var resp = await _http.GetFromJsonAsync<Dictionary<string, string[]>>(url, ct);
            // Filter out the built-in "consul" service
            return resp?.Keys.Where(k => k != "consul").ToList() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list Consul services.");
            return [];
        }
    }

    /// <summary>
    /// Every registered instance of <paramref name="service"/>, passing or not, in
    /// <paramref name="consulNamespace"/> and <paramref name="datacenter"/> when given
    /// (GET /v1/health/service/:name). Throws, with Consul's status code, when Consul can't answer.
    /// </summary>
    public async Task<IReadOnlyList<ConsulInstance>> GetServiceInstancesAsync(
        string service, string? consulNamespace, string? datacenter, CancellationToken ct = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(consulNamespace))
        {
            query.Add($"ns={Uri.EscapeDataString(consulNamespace)}");
        }

        if (!string.IsNullOrWhiteSpace(datacenter))
        {
            query.Add($"dc={Uri.EscapeDataString(datacenter)}");
        }

        var url = $"v1/health/service/{Uri.EscapeDataString(service)}" + (query.Count > 0 ? "?" + string.Join('&', query) : "");
        var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            throw new HttpRequestException(
                $"Consul answered {(int)resp.StatusCode} {resp.ReasonPhrase}{(body.Length > 0 ? ": " + body : "")}",
                null, resp.StatusCode);
        }

        var entries = await resp.Content.ReadFromJsonAsync<List<ConsulHealthEntry>>(ct) ?? [];
        return
        [
            .. entries.Select(e => new ConsulInstance(
                e.Service?.Id ?? "",
                e.Checks is { } checks && checks.All(c => string.Equals(c.Status, "passing", StringComparison.Ordinal))))
        ];
    }

    public void Dispose() => _http.Dispose();

    private sealed class ConsulHealthEntry
    {
        [JsonPropertyName("Service")]
        public ConsulServiceEntry? Service { get; set; }

        [JsonPropertyName("Checks")]
        public List<ConsulCheckEntry>? Checks { get; set; }
    }

    private sealed class ConsulCheckEntry
    {
        [JsonPropertyName("Status")]
        public string? Status { get; set; }
    }

    private sealed class ConsulServiceEntry
    {
        [JsonPropertyName("ID")]
        public string Id { get; set; } = string.Empty;
    }
}
