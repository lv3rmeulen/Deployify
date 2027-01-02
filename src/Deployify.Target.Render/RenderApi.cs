using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Render;

// Field names follow Render's public API (https://api-docs.render.com), version 1.

public sealed record RenderOwner(string Id, string Name);

public sealed record RenderProject(string Id, string Name, IReadOnlyList<string> EnvironmentIds);

/// <summary>A project environment and what is in it: services, Postgres databases and Key Value instances.</summary>
public sealed record RenderEnvironment(
    string Id, string Name, string ProjectId,
    IReadOnlyList<string> ServiceIds, IReadOnlyList<string> PostgresIds, IReadOnlyList<string> KeyValueIds);

public sealed record RenderDisk(string Id, string Name, string MountPath, int SizeGB);

/// <summary>A service as the API returns it. <see cref="Slug"/> is its hostname on the private network.</summary>
public sealed record RenderService
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Slug { get; init; }

    /// <summary><c>web_service</c>, <c>private_service</c>, <c>background_worker</c>, …</summary>
    public required string Type { get; init; }

    public string? ImagePath { get; init; }
    public string? Plan { get; init; }
    public string? Region { get; init; }
    public int NumInstances { get; init; } = 1;
    public string? HealthCheckPath { get; init; }
    public RenderDisk? Disk { get; init; }
    public string? EnvironmentId { get; init; }

    /// <summary>The public URL of a web service.</summary>
    public string? Url { get; init; }

    public string? RegistryCredentialId { get; init; }

    /// <summary><c>enabled</c> or <c>disabled</c>: whether a web service answers on its onrender.com subdomain.</summary>
    public string? RenderSubdomainPolicy { get; init; }

    public bool Suspended { get; init; }
}

/// <summary>
/// A deploy. Status is <c>live</c> when it went live. <see cref="Trigger"/> says what started it
/// (<c>api</c>, <c>manual</c>, <c>rollback</c>, …) and <see cref="ImageRef"/> which image it was started with.
/// </summary>
public sealed record RenderDeploy(string Id, string Status, string? Trigger = null, string? ImageRef = null)
{
    public bool IsLive => Status == "live";

    public bool IsFinished => Status is "live" or "deactivated" or "build_failed" or "update_failed" or "canceled" or "pre_deploy_failed";

    /// <summary>Live, or replaced by a newer deploy after it went live.</summary>
    public bool Succeeded => Status is "live" or "deactivated";
}

/// <summary>A Render Postgres database or Key Value instance.</summary>
public sealed record RenderDatastore(
    string Id, string Name, string Status, string? Plan, string? Region, string? EnvironmentId,
    string? Version = null, string? DatabaseName = null)
{
    public bool IsAvailable => Status == "available";
}

/// <summary>
/// How services on the private network connect: <c>postgresql://user:pass@dpg-…-a/db</c> or
/// <c>redis://red-…:6379</c>.
/// </summary>
public sealed record RenderConnectionInfo(string InternalConnectionString);

public sealed record RenderRegistryCredential(string Id, string Name, string Registry, string Username);

public sealed record RenderCustomDomain(string Id, string Name, string VerificationStatus);

public sealed record RenderLog(string Id, DateTimeOffset Timestamp, string Message, string? Instance, string? Level);

/// <summary>A page of logs; ask again from <see cref="NextStartTime"/> (forward) or <see cref="NextEndTime"/> (backward) when <see cref="HasMore"/>.</summary>
public sealed record RenderLogPage(IReadOnlyList<RenderLog> Logs, bool HasMore, DateTimeOffset? NextStartTime, DateTimeOffset? NextEndTime);

public sealed record RenderLogQuery(
    string OwnerId, IReadOnlyList<string> ResourceIds, DateTimeOffset? StartTime, DateTimeOffset? EndTime,
    bool Backward, int Limit);

/// <summary>An error the API returned: <see cref="StatusCode"/> and Render's own message.</summary>
public sealed class RenderApiException(HttpStatusCode statusCode, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>True when Render rejected the request itself (a bad body), not when it couldn't be asked.</summary>
    public bool IsRejection => (int)StatusCode is >= 400 and < 500 and not 401 and not 403 and not 429;
}

/// <summary>The Render API calls the target makes. Tests use a fake.</summary>
public interface IRenderApi
{
    /// <summary>Null when the key works; otherwise why not.</summary>
    Task<string?> PingAsync(CancellationToken ct);

    Task<IReadOnlyList<RenderOwner>> ListOwnersAsync(CancellationToken ct);

    Task<RenderProject?> FindProjectAsync(string ownerId, string name, CancellationToken ct);

    /// <summary>Creates a project with one environment.</summary>
    Task<RenderProject> CreateProjectAsync(string ownerId, string name, string environment, CancellationToken ct);

    Task<RenderEnvironment?> FindEnvironmentAsync(string projectId, string name, CancellationToken ct);

    Task<RenderEnvironment> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct);

    /// <summary>Moves services or datastores into an environment.</summary>
    Task AddToEnvironmentAsync(string environmentId, IReadOnlyList<string> resourceIds, CancellationToken ct);

    /// <summary>The services named exactly <paramref name="name"/> in the workspace, wherever they are.</summary>
    Task<IReadOnlyList<RenderService>> FindServicesAsync(string ownerId, string name, CancellationToken ct);

    Task<IReadOnlyList<RenderService>> ListServicesAsync(string ownerId, string environmentId, CancellationToken ct);

    Task<RenderService?> GetServiceAsync(string serviceId, CancellationToken ct);

    /// <summary>POST /services. Render starts the first deploy itself and returns its ID.</summary>
    Task<(RenderService Service, string? DeployId)> CreateServiceAsync(JsonObject body, CancellationToken ct);

    Task<RenderService> UpdateServiceAsync(string serviceId, JsonObject body, CancellationToken ct);

    Task ScaleServiceAsync(string serviceId, int instances, CancellationToken ct);

    Task DeleteServiceAsync(string serviceId, CancellationToken ct);

    /// <summary>The service's environment variables, values included.</summary>
    Task<IReadOnlyDictionary<string, string>> GetEnvVarsAsync(string serviceId, CancellationToken ct);

    /// <summary>Replaces all the service's environment variables. Doesn't deploy.</summary>
    Task SetEnvVarsAsync(string serviceId, IReadOnlyDictionary<string, string> env, CancellationToken ct);

    Task<RenderDisk> AddDiskAsync(string serviceId, string name, string mountPath, int sizeGB, CancellationToken ct);

    Task UpdateDiskAsync(string diskId, string mountPath, int sizeGB, CancellationToken ct);

    Task<IReadOnlyList<RenderCustomDomain>> ListCustomDomainsAsync(string serviceId, CancellationToken ct);

    Task AddCustomDomainAsync(string serviceId, string name, CancellationToken ct);

    /// <summary>Deploys <paramref name="imageUrl"/> (with the service's current settings and variables).</summary>
    Task<RenderDeploy> DeployAsync(string serviceId, string imageUrl, CancellationToken ct);

    Task<RenderDeploy?> GetDeployAsync(string serviceId, string deployId, CancellationToken ct);

    /// <summary>The service's most recent deploys, newest first.</summary>
    Task<IReadOnlyList<RenderDeploy>> ListDeploysAsync(string serviceId, int limit, CancellationToken ct);

    /// <summary>
    /// Starts a new deploy from an earlier one's image, start command, instance count and
    /// environment variables (<c>POST /services/{id}/rollback</c>).
    /// </summary>
    Task<RenderDeploy> RollbackAsync(string serviceId, string deployId, CancellationToken ct);

    Task<RenderDatastore?> FindPostgresAsync(string ownerId, string name, CancellationToken ct);

    Task<RenderDatastore?> GetPostgresAsync(string id, CancellationToken ct);

    Task<RenderDatastore> CreatePostgresAsync(JsonObject body, CancellationToken ct);

    Task<RenderConnectionInfo> GetPostgresConnectionAsync(string id, CancellationToken ct);

    Task DeletePostgresAsync(string id, CancellationToken ct);

    Task<RenderDatastore?> FindKeyValueAsync(string ownerId, string name, CancellationToken ct);

    Task<RenderDatastore?> GetKeyValueAsync(string id, CancellationToken ct);

    Task<RenderDatastore> CreateKeyValueAsync(JsonObject body, CancellationToken ct);

    Task<RenderConnectionInfo> GetKeyValueConnectionAsync(string id, CancellationToken ct);

    Task DeleteKeyValueAsync(string id, CancellationToken ct);

    Task<RenderRegistryCredential?> FindRegistryCredentialAsync(string ownerId, string name, CancellationToken ct);

    /// <summary>Creates the credential, or updates it when <paramref name="id"/> is given.</summary>
    Task<RenderRegistryCredential> SaveRegistryCredentialAsync(
        string? id, string ownerId, string name, string registry, string username, string token, CancellationToken ct);

    Task<RenderLogPage> ListLogsAsync(RenderLogQuery query, CancellationToken ct);
}

/// <summary><see cref="IRenderApi"/> over HTTPS, authenticated with an API key.</summary>
public sealed class RenderApi : IRenderApi, IDisposable
{
    public static readonly Uri DefaultBaseAddress = new("https://api.render.com/v1/");

    private const int PageSize = 100;

    private readonly HttpClient _http;

    public RenderApi(string token, HttpMessageHandler? handler = null, Uri? baseAddress = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = baseAddress ?? DefaultBaseAddress;
        _http.Timeout = TimeSpan.FromSeconds(100);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("deployify-target-render", "1.0"));
    }

    public void Dispose() => _http.Dispose();

    public async Task<string?> PingAsync(CancellationToken ct)
    {
        try
        {
            return (await ListOwnersAsync(ct)).Count == 0 ? "The Render API key can't see any workspace." : null;
        }
        catch (RenderApiException ex)
        {
            return ex.StatusCode == HttpStatusCode.Unauthorized
                ? "Render rejected the API key (401). Check the key and that it hasn't been revoked."
                : ex.Message;
        }
        catch (HttpRequestException ex)
        {
            return $"Couldn't reach the Render API: {ex.Message}";
        }
    }

    public async Task<IReadOnlyList<RenderOwner>> ListOwnersAsync(CancellationToken ct)
        => [.. (await ListAsync("owners", "owner", ct)).Select(o => new RenderOwner(Str(o["id"]) ?? "", Str(o["name"]) ?? ""))];

    public async Task<RenderProject?> FindProjectAsync(string ownerId, string name, CancellationToken ct)
        => (await ListAsync($"projects?ownerId={E(ownerId)}&name={E(name)}", "project", ct))
            .Select(ReadProject).FirstOrDefault(p => p?.Name == name);

    public async Task<RenderProject> CreateProjectAsync(string ownerId, string name, string environment, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["name"] = name,
            ["ownerId"] = ownerId,
            ["environments"] = new JsonArray(new JsonObject { ["name"] = environment })
        };
        return ReadProject(await SendAsync(HttpMethod.Post, "projects", body, ct))
               ?? throw new InvalidOperationException("Render created the project but returned none.");
    }

    public async Task<RenderEnvironment?> FindEnvironmentAsync(string projectId, string name, CancellationToken ct)
        => (await ListAsync($"environments?projectId={E(projectId)}&name={E(name)}", "environment", ct))
            .Select(ReadEnvironment).FirstOrDefault(e => e?.Name == name);

    public async Task<RenderEnvironment> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct)
        => ReadEnvironment(await SendAsync(HttpMethod.Post, "environments", new JsonObject { ["name"] = name, ["projectId"] = projectId }, ct))
           ?? throw new InvalidOperationException("Render created the environment but returned none.");

    public Task AddToEnvironmentAsync(string environmentId, IReadOnlyList<string> resourceIds, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"environments/{E(environmentId)}/resources",
            new JsonObject { ["resourceIds"] = new JsonArray([.. resourceIds.Select(id => (JsonNode)JsonValue.Create(id))]) }, ct);

    public async Task<IReadOnlyList<RenderService>> FindServicesAsync(string ownerId, string name, CancellationToken ct)
        => [.. (await ListAsync($"services?ownerId={E(ownerId)}&name={E(name)}&includePreviews=false", "service", ct))
            .Select(ReadService).OfType<RenderService>().Where(s => s.Name == name)];

    public async Task<IReadOnlyList<RenderService>> ListServicesAsync(string ownerId, string environmentId, CancellationToken ct)
        => [.. (await ListAsync($"services?ownerId={E(ownerId)}&environmentId={E(environmentId)}&includePreviews=false", "service", ct))
            .Select(ReadService).OfType<RenderService>()];

    public async Task<RenderService?> GetServiceAsync(string serviceId, CancellationToken ct)
    {
        try
        {
            return ReadService(await SendAsync(HttpMethod.Get, $"services/{E(serviceId)}", null, ct));
        }
        catch (RenderApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<(RenderService Service, string? DeployId)> CreateServiceAsync(JsonObject body, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "services", body, ct);
        // The response is { service, deployId }; older answers were the service itself.
        var service = ReadService(result?["service"] ?? result)
                      ?? throw new InvalidOperationException("Render created the service but returned none.");
        return (service, Str(result?["deployId"]));
    }

    public async Task<RenderService> UpdateServiceAsync(string serviceId, JsonObject body, CancellationToken ct)
        => ReadService(await SendAsync(HttpMethod.Patch, $"services/{E(serviceId)}", body, ct))
           ?? throw new InvalidOperationException("Render updated the service but returned none.");

    public Task ScaleServiceAsync(string serviceId, int instances, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"services/{E(serviceId)}/scale", new JsonObject { ["numInstances"] = instances }, ct);

    public async Task DeleteServiceAsync(string serviceId, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"services/{E(serviceId)}", null, ct);
        }
        catch (RenderApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<IReadOnlyDictionary<string, string>> GetEnvVarsAsync(string serviceId, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var env in await ListAsync($"services/{E(serviceId)}/env-vars", "envVar", ct))
        {
            if (Str(env["key"]) is { } key)
            {
                result[key] = Str(env["value"]) ?? "";
            }
        }

        return result;
    }

    public Task SetEnvVarsAsync(string serviceId, IReadOnlyDictionary<string, string> env, CancellationToken ct)
        => SendAsync(HttpMethod.Put, $"services/{E(serviceId)}/env-vars", EnvArray(env), ct);

    public async Task<RenderDisk> AddDiskAsync(string serviceId, string name, string mountPath, int sizeGB, CancellationToken ct)
    {
        var body = new JsonObject { ["serviceId"] = serviceId, ["name"] = name, ["mountPath"] = mountPath, ["sizeGB"] = sizeGB };
        return ReadDisk(await SendAsync(HttpMethod.Post, "disks", body, ct))
               ?? throw new InvalidOperationException("Render added the disk but returned none.");
    }

    public Task UpdateDiskAsync(string diskId, string mountPath, int sizeGB, CancellationToken ct)
        => SendAsync(HttpMethod.Patch, $"disks/{E(diskId)}", new JsonObject { ["mountPath"] = mountPath, ["sizeGB"] = sizeGB }, ct);

    public async Task<IReadOnlyList<RenderCustomDomain>> ListCustomDomainsAsync(string serviceId, CancellationToken ct)
        => [.. (await ListAsync($"services/{E(serviceId)}/custom-domains", "customDomain", ct))
            .Select(d => new RenderCustomDomain(Str(d["id"]) ?? "", Str(d["name"]) ?? "", Str(d["verificationStatus"]) ?? ""))];

    public Task AddCustomDomainAsync(string serviceId, string name, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"services/{E(serviceId)}/custom-domains", new JsonObject { ["name"] = name }, ct);

    public async Task<RenderDeploy> DeployAsync(string serviceId, string imageUrl, CancellationToken ct)
        => ReadDeploy(await SendAsync(HttpMethod.Post, $"services/{E(serviceId)}/deploys", new JsonObject { ["imageUrl"] = imageUrl }, ct))
           ?? throw new InvalidOperationException("Render started a deploy but returned none.");

    public async Task<IReadOnlyList<RenderDeploy>> ListDeploysAsync(string serviceId, int limit, CancellationToken ct)
        => [.. (await SendAsync(HttpMethod.Get, $"services/{E(serviceId)}/deploys?limit={limit}", null, ct) as JsonArray ?? [])
            .Select(n => ReadDeploy(n?["deploy"] ?? n)).OfType<RenderDeploy>()];

    public async Task<RenderDeploy> RollbackAsync(string serviceId, string deployId, CancellationToken ct)
        => ReadDeploy(await SendAsync(HttpMethod.Post, $"services/{E(serviceId)}/rollback", new JsonObject { ["deployId"] = deployId }, ct))
           ?? throw new InvalidOperationException("Render started a rollback but returned no deploy.");

    public async Task<RenderDeploy?> GetDeployAsync(string serviceId, string deployId, CancellationToken ct)
    {
        try
        {
            return ReadDeploy(await SendAsync(HttpMethod.Get, $"services/{E(serviceId)}/deploys/{E(deployId)}", null, ct));
        }
        catch (RenderApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<RenderDatastore?> FindPostgresAsync(string ownerId, string name, CancellationToken ct)
        => (await ListAsync($"postgres?ownerId={E(ownerId)}&name={E(name)}", "postgres", ct))
            .Select(ReadDatastore).FirstOrDefault(d => d?.Name == name);

    public Task<RenderDatastore?> GetPostgresAsync(string id, CancellationToken ct) => GetDatastoreAsync($"postgres/{E(id)}", ct);

    public async Task<RenderDatastore> CreatePostgresAsync(JsonObject body, CancellationToken ct)
        => ReadDatastore(await SendAsync(HttpMethod.Post, "postgres", body, ct))
           ?? throw new InvalidOperationException("Render created the database but returned none.");

    public async Task<RenderConnectionInfo> GetPostgresConnectionAsync(string id, CancellationToken ct)
        => ReadConnection(await SendAsync(HttpMethod.Get, $"postgres/{E(id)}/connection-info", null, ct));

    public Task DeletePostgresAsync(string id, CancellationToken ct) => DeleteQuietlyAsync($"postgres/{E(id)}", ct);

    public async Task<RenderDatastore?> FindKeyValueAsync(string ownerId, string name, CancellationToken ct)
        => (await ListAsync($"key-value?ownerId={E(ownerId)}&name={E(name)}", "keyValue", ct))
            .Select(ReadDatastore).FirstOrDefault(d => d?.Name == name);

    public Task<RenderDatastore?> GetKeyValueAsync(string id, CancellationToken ct) => GetDatastoreAsync($"key-value/{E(id)}", ct);

    public async Task<RenderDatastore> CreateKeyValueAsync(JsonObject body, CancellationToken ct)
        => ReadDatastore(await SendAsync(HttpMethod.Post, "key-value", body, ct))
           ?? throw new InvalidOperationException("Render created the Key Value instance but returned none.");

    public async Task<RenderConnectionInfo> GetKeyValueConnectionAsync(string id, CancellationToken ct)
        => ReadConnection(await SendAsync(HttpMethod.Get, $"key-value/{E(id)}/connection-info", null, ct));

    public Task DeleteKeyValueAsync(string id, CancellationToken ct) => DeleteQuietlyAsync($"key-value/{E(id)}", ct);

    public async Task<RenderRegistryCredential?> FindRegistryCredentialAsync(string ownerId, string name, CancellationToken ct)
    {
        // This list returns the credentials themselves, not cursor wrappers.
        var result = await SendAsync(HttpMethod.Get, $"registrycredentials?ownerId={E(ownerId)}&name={E(name)}&limit={PageSize}", null, ct);
        return (result as JsonArray ?? []).Select(n => n?["registryCredential"] ?? n).Select(ReadCredential).FirstOrDefault(c => c?.Name == name);
    }

    public async Task<RenderRegistryCredential> SaveRegistryCredentialAsync(
        string? id, string ownerId, string name, string registry, string username, string token, CancellationToken ct)
    {
        var body = new JsonObject { ["name"] = name, ["registry"] = registry, ["username"] = username, ["authToken"] = token };
        JsonNode? result;
        if (id is null)
        {
            body["ownerId"] = ownerId;
            result = await SendAsync(HttpMethod.Post, "registrycredentials", body, ct);
        }
        else
        {
            result = await SendAsync(HttpMethod.Patch, $"registrycredentials/{E(id)}", body, ct);
        }

        return ReadCredential(result) ?? throw new InvalidOperationException("Render saved the registry credential but returned none.");
    }

    public async Task<RenderLogPage> ListLogsAsync(RenderLogQuery query, CancellationToken ct)
    {
        var path = new StringBuilder($"logs?ownerId={E(query.OwnerId)}&direction={(query.Backward ? "backward" : "forward")}");
        path.Append("&limit=").Append(query.Limit.ToString(CultureInfo.InvariantCulture));
        foreach (var id in query.ResourceIds)
        {
            path.Append("&resource=").Append(E(id));
        }

        path.Append("&type=app");
        if (query.StartTime is { } start)
        {
            path.Append("&startTime=").Append(E(start.ToString("O", CultureInfo.InvariantCulture)));
        }

        if (query.EndTime is { } end)
        {
            path.Append("&endTime=").Append(E(end.ToString("O", CultureInfo.InvariantCulture)));
        }

        var result = await SendAsync(HttpMethod.Get, path.ToString(), null, ct);
        var logs = (result?["logs"]?.AsArray() ?? [])
            .Select(l =>
            {
                var labels = (l?["labels"]?.AsArray() ?? []).ToDictionary(
                    x => Str(x?["name"]) ?? "", x => Str(x?["value"]), StringComparer.Ordinal);
                return new RenderLog(
                    Str(l?["id"]) ?? "",
                    Time(l?["timestamp"]) ?? DateTimeOffset.MinValue,
                    Str(l?["message"]) ?? "",
                    labels.GetValueOrDefault("instance"),
                    labels.GetValueOrDefault("level"));
            })
            .ToList();
        return new RenderLogPage(logs, result?["hasMore"]?.GetValue<bool>() == true, Time(result?["nextStartTime"]), Time(result?["nextEndTime"]));
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    internal static JsonArray EnvArray(IReadOnlyDictionary<string, string> env)
        => new([.. env.OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => (JsonNode)new JsonObject { ["key"] = e.Key, ["value"] = e.Value })]);

    /// <summary>Every item of a cursor-paged list, unwrapped from its <c>{ cursor, &lt;item&gt; }</c> wrapper.</summary>
    private async Task<List<JsonNode>> ListAsync(string path, string item, CancellationToken ct)
    {
        var items = new List<JsonNode>();
        string? cursor = null;
        while (true)
        {
            var separator = path.Contains('?') ? '&' : '?';
            var page = await SendAsync(HttpMethod.Get,
                $"{path}{separator}limit={PageSize}{(cursor is null ? "" : "&cursor=" + E(cursor))}", null, ct) as JsonArray ?? [];
            foreach (var entry in page)
            {
                if ((entry?[item] ?? entry) is { } node)
                {
                    items.Add(node);
                }
            }

            cursor = Str(page.LastOrDefault()?["cursor"]);
            if (page.Count < PageSize || cursor is null)
            {
                return items;
            }
        }
    }

    private async Task<RenderDatastore?> GetDatastoreAsync(string path, CancellationToken ct)
    {
        try
        {
            return ReadDatastore(await SendAsync(HttpMethod.Get, path, null, ct));
        }
        catch (RenderApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task DeleteQuietlyAsync(string path, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, path, null, ct);
        }
        catch (RenderApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            // Rate limited: wait as long as Render asks (capped) and try again, a few times.
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 4)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
                await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, ct);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = text;
                try
                {
                    message = Str(JsonNode.Parse(text)?["message"]) ?? text;
                }
                catch (JsonException)
                {
                }

                throw new RenderApiException(response.StatusCode,
                    $"Render API {method} /{path.Split('?')[0]} failed ({(int)response.StatusCode}): {message}");
            }

            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
    }

    private static string E(string value) => Uri.EscapeDataString(value);

    internal static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static DateTimeOffset? Time(JsonNode? node)
        => Str(node) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    private static List<string> Ids(JsonNode? node) => [.. (node?.AsArray() ?? []).Select(Str).OfType<string>()];

    private static RenderProject? ReadProject(JsonNode? p)
        => Str(p?["id"]) is not { } id ? null : new RenderProject(id, Str(p!["name"]) ?? "", Ids(p["environmentIds"]));

    internal static RenderEnvironment? ReadEnvironment(JsonNode? e)
        => Str(e?["id"]) is not { } id
            ? null
            : new RenderEnvironment(id, Str(e!["name"]) ?? "", Str(e["projectId"]) ?? "",
                Ids(e["serviceIds"]), Ids(e["databasesIds"]), Ids(e["redisIds"]));

    internal static RenderService? ReadService(JsonNode? s)
    {
        if (Str(s?["id"]) is not { } id)
        {
            return null;
        }

        var details = s!["serviceDetails"];
        return new RenderService
        {
            Id = id,
            Name = Str(s["name"]) ?? "",
            Slug = Str(s["slug"]) ?? "",
            Type = Str(s["type"]) ?? "",
            ImagePath = Str(s["imagePath"]),
            Plan = Str(details?["plan"]),
            Region = Str(details?["region"]),
            NumInstances = details?["numInstances"] is JsonValue n && n.TryGetValue<int>(out var count) ? count : 1,
            HealthCheckPath = Str(details?["healthCheckPath"]) is { Length: > 0 } path ? path : null,
            Disk = ReadDisk(details?["disk"]),
            EnvironmentId = Str(s["environmentId"]),
            Url = Str(details?["url"]),
            RegistryCredentialId = Str(s["registryCredential"]?["id"]),
            RenderSubdomainPolicy = Str(details?["renderSubdomainPolicy"]),
            Suspended = Str(s["suspended"]) == "suspended"
        };
    }

    private static RenderDisk? ReadDisk(JsonNode? d)
        => Str(d?["id"]) is not { } id
            ? null
            : new RenderDisk(id, Str(d!["name"]) ?? "", Str(d["mountPath"]) ?? "",
                d["sizeGB"] is JsonValue v && v.TryGetValue<int>(out var size) ? size : 0);

    private static RenderDeploy? ReadDeploy(JsonNode? d)
        => Str(d?["id"]) is not { } id
            ? null
            : new RenderDeploy(id, Str(d!["status"]) ?? "created", Str(d["trigger"]), Str(d["image"]?["ref"]));

    private static RenderDatastore? ReadDatastore(JsonNode? d)
        => Str(d?["id"]) is not { } id
            ? null
            : new RenderDatastore(id, Str(d!["name"]) ?? "", Str(d["status"]) ?? "unknown", Str(d["plan"]), Str(d["region"]),
                Str(d["environmentId"]), Str(d["version"]), Str(d["databaseName"]));

    private static RenderConnectionInfo ReadConnection(JsonNode? c)
        => new(Str(c?["internalConnectionString"])
               ?? throw new InvalidOperationException("Render returned no internal connection string."));

    private static RenderRegistryCredential? ReadCredential(JsonNode? c)
        => Str(c?["id"]) is not { } id
            ? null
            : new RenderRegistryCredential(id, Str(c!["name"]) ?? "", Str(c["registry"]) ?? "", Str(c["username"]) ?? "");
}
