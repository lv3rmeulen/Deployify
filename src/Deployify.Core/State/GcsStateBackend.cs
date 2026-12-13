using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;

namespace Deployify.Core.State;

/// <summary>
/// A Google Cloud Storage bucket, through the JSON API. The version tag is the object's
/// generation; writes and deletes send <c>ifGenerationMatch</c> (0 to create), so GCS rejects a
/// conflicting change with 412. Authenticates with an OAuth access token, or else with one for
/// the signed-in gcloud account (<c>gcloud auth print-access-token</c>).
/// </summary>
public sealed class GcsStateBackend : IStateBackend, IDisposable
{
    /// <summary>How often a request GCS answered with 429 is sent again before giving up.</summary>
    private const int RateLimitRetries = 4;

    private readonly HttpClient _http;
    private readonly string _bucket;
    private readonly string? _token;
    private readonly string? _project;
    private readonly IProcessRunner _processes;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private string? _bearer;
    private DateTimeOffset _bearerExpires;

    public GcsStateBackend(
        GcsStateConfig config,
        HttpMessageHandler? handler = null,
        IProcessRunner? processes = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        if (string.IsNullOrWhiteSpace(config.Bucket))
        {
            throw new StateBackendException("state.gcs.bucket is required for the Gcs state backend.");
        }

        var endpoint = (string.IsNullOrWhiteSpace(config.Endpoint) ? "https://storage.googleapis.com" : config.Endpoint).TrimEnd('/');
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(endpoint + "/");
        _bucket = config.Bucket;
        _token = Secrets.Resolve(config.AccessToken, "DEPLOYIFY_STATE_GCS_TOKEN");
        _project = string.IsNullOrWhiteSpace(config.Project) ? null : config.Project;
        _processes = processes ?? ProcessRunner.Default;
        _delay = delay ?? Task.Delay;
        Description = $"gs://{config.Bucket}";
    }

    public string Description { get; }

    public async Task<StateBlob?> ReadAsync(string key, CancellationToken ct = default)
    {
        using var resp = await SendAsync(HttpMethod.Get, $"{ObjectUrl(key)}?alt=media", null, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureAsync(resp, $"read {key}", ct);
        var generation = resp.Headers.TryGetValues("x-goog-generation", out var g) ? g.First() : null;
        if (string.IsNullOrEmpty(generation))
        {
            throw new StateBackendException($"GCS returned no generation for {key}.");
        }

        return new StateBlob(await resp.Content.ReadAsByteArrayAsync(ct), generation);
    }

    public async Task<string> WriteAsync(string key, byte[] data, string? expectedETag, CancellationToken ct = default)
    {
        var url = $"upload/storage/v1/b/{Uri.EscapeDataString(_bucket)}/o?uploadType=media" +
                  $"&name={Uri.EscapeDataString(key)}&ifGenerationMatch={Generation(expectedETag)}";
        using var resp = await SendAsync(HttpMethod.Post, url, data, ct);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new StateConflictException(key, expectedETag is null ? "it already exists" : null);
        }

        await EnsureAsync(resp, $"write {key}", ct);
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return json.RootElement.TryGetProperty("generation", out var gen) && gen.GetString() is { Length: > 0 } tag
            ? tag
            : throw new StateBackendException($"GCS returned no generation after writing {key}.");
    }

    public async Task DeleteAsync(string key, string? expectedETag, CancellationToken ct = default)
    {
        var url = ObjectUrl(key) + (expectedETag is null ? "" : $"?ifGenerationMatch={Generation(expectedETag)}");
        using var resp = await SendAsync(HttpMethod.Delete, url, null, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new StateConflictException(key);
        }

        await EnsureAsync(resp, $"delete {key}", ct);
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var keys = new List<string>();
        string? pageToken = null;
        do
        {
            var url = $"storage/v1/b/{Uri.EscapeDataString(_bucket)}/o?prefix={Uri.EscapeDataString(prefix)}" +
                      "&fields=items(name),nextPageToken" +
                      (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            using var resp = await SendAsync(HttpMethod.Get, url, null, ct);
            await EnsureAsync(resp, $"list {prefix}", ct);
            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (json.RootElement.TryGetProperty("items", out var items))
            {
                keys.AddRange(items.EnumerateArray()
                    .Select(i => i.TryGetProperty("name", out var n) ? n.GetString() : null)
                    .OfType<string>());
            }

            pageToken = json.RootElement.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
        }
        while (!string.IsNullOrEmpty(pageToken));

        return [.. keys.Order(StringComparer.Ordinal)];
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Object names are one path segment in the JSON API: slashes are escaped too.</summary>
    private string ObjectUrl(string key)
        => $"storage/v1/b/{Uri.EscapeDataString(_bucket)}/o/{Uri.EscapeDataString(key)}";

    /// <summary>The generation a precondition quotes: 0 means "doesn't exist yet".</summary>
    private static string Generation(string? tag)
    {
        if (tag is null)
        {
            return "0";
        }

        return long.TryParse(tag, NumberStyles.None, CultureInfo.InvariantCulture, out var g) && g > 0
            ? tag
            // Not a generation (e.g. a tag from another backend): it can't match any object.
            : long.MaxValue.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Sends a request, retrying while GCS answers 429. GCS allows about one write per second to
    /// one object; a 429 means the change was not made, so sending it again is safe. A 401 with a
    /// gcloud token is sent once more with a fresh one: gcloud may hand out a cached token that
    /// expires sooner than this backend keeps it, and a rejected request changed nothing either.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, byte[]? body, CancellationToken ct)
    {
        var refreshed = false;
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await BearerAsync(ct));
            if (_project is not null)
            {
                req.Headers.TryAddWithoutValidation("x-goog-user-project", _project);
            }

            if (body is not null)
            {
                req.Content = new ByteArrayContent(body);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new StateBackendException($"Cannot reach {Description}: {ex.Message}", ex);
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized && _token is null && !refreshed)
            {
                resp.Dispose();
                refreshed = true;
                _bearer = null;
                attempt--; // not a rate-limit retry
                continue;
            }

            if (resp.StatusCode != HttpStatusCode.TooManyRequests || attempt >= RateLimitRetries)
            {
                return resp;
            }

            resp.Dispose();
            await _delay(TimeSpan.FromMilliseconds(500 * (1 << attempt)), ct);
        }
    }

    /// <summary>The configured token, or one from gcloud reused until shortly before it expires.</summary>
    private async Task<string> BearerAsync(CancellationToken ct)
    {
        if (_token is not null)
        {
            return _token;
        }

        if (_bearer is not null && DateTimeOffset.UtcNow < _bearerExpires)
        {
            return _bearer;
        }

        ProcessResult result;
        try
        {
            result = await _processes.RunAsync(new ProcessSpec("gcloud", ["auth", "print-access-token", "--quiet"])
            {
                Sensitive = true
            }, ct);
        }
        catch (ToolNotFoundException ex)
        {
            throw new StateBackendException(
                "The Gcs state backend needs the gcloud CLI to sign in, or an access token in state.gcs.accessToken.", ex);
        }

        if (!result.Ok || string.IsNullOrWhiteSpace(result.Stdout))
        {
            throw new StateBackendException($"Could not get a Google Cloud access token from gcloud: {result.ErrorOrOutput.Trim()}");
        }

        _bearer = result.Stdout.Trim();
        // gcloud tokens last an hour; refresh well before that.
        _bearerExpires = DateTimeOffset.UtcNow.AddMinutes(30);
        return _bearer;
    }

    private static async Task EnsureAsync(HttpResponseMessage resp, string action, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new StateBackendException($"GCS state {action} failed ({(int)resp.StatusCode}): {body.Trim()}");
        }
    }
}
