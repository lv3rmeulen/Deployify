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

namespace Deployify.Target.Fly;

// Field names follow the Fly Machines API (https://fly.io/docs/machines/api/), version 1, as the
// official Go client (github.com/superfly/fly-go/flaps) uses it.

public sealed record FlyApp(string Id, string Name, string Status, string? OrgSlug);

/// <summary>A Machine as the API returns it.</summary>
public sealed record FlyMachine
{
    public required string Id { get; init; }
    public string Name { get; init; } = "";

    /// <summary><c>created</c>, <c>starting</c>, <c>started</c>, <c>stopping</c>, <c>stopped</c>, <c>suspended</c>, <c>replacing</c>, <c>destroyed</c>, <c>failed</c>, …</summary>
    public string State { get; init; } = "";

    public string Region { get; init; } = "";

    /// <summary>Changes with every version of the Machine: an update gives it a new one.</summary>
    public string InstanceId { get; init; } = "";

    public JsonObject? Config { get; init; }

    public IReadOnlyList<FlyCheckStatus> Checks { get; init; } = [];

    /// <summary>The exit code of the Machine's last exit, when its events say.</summary>
    public int? LastExitCode { get; init; }

    public string? Image => FlyApi.Str(Config?["image"]);

    public IReadOnlyDictionary<string, string> Metadata
        => Config?["metadata"] is JsonObject m
            ? m.Where(kv => FlyApi.Str(kv.Value) is not null).ToDictionary(kv => kv.Key, kv => FlyApi.Str(kv.Value)!, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    public string? MountedVolume => FlyApi.Str(Config?["mounts"]?.AsArray().FirstOrDefault()?["volume"]);

    public bool IsGone => State is "destroyed" or "destroying";
}

/// <summary>A check's last result: <c>passing</c>, <c>warning</c> or <c>critical</c>.</summary>
public sealed record FlyCheckStatus(string Name, string Status, string? Output);

public sealed record FlyVolume(string Id, string Name, string Region, int SizeGB, string? AttachedMachineId, string State);

/// <summary>
/// An app's secrets. <see cref="Values"/> holds their values when the token may read them,
/// otherwise null values: Deployify then can't tell whether a secret changed.
/// </summary>
public sealed record FlySecrets(IReadOnlyDictionary<string, string?> Values, bool ValuesKnown)
{
    public static readonly FlySecrets None = new(new Dictionary<string, string?>(), true);
}

/// <summary>An IP address of an app. Type is <c>v4</c>, <c>shared_v4</c>, <c>v6</c> or <c>private_v6</c> (Flycast).</summary>
public sealed record FlyIp(string Address, string Type);

public sealed record FlyCertificate(string Hostname, string Status);

/// <summary>A Managed Postgres cluster.</summary>
public sealed record FlyPostgres
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Status { get; init; } = "";
    public string? Region { get; init; }
    public string? Plan { get; init; }
    public string? PgMajorVersion { get; init; }
    public string? OrgSlug { get; init; }
    public string? DirectHost { get; init; }
    public int DirectPort { get; init; } = 5432;
    public string? PoolerHost { get; init; }
    public int PoolerPort { get; init; } = 5432;

    /// <summary>The apps recorded as using the cluster (<c>fly mpg attach</c>).</summary>
    public IReadOnlyList<string> AttachedApps { get; init; } = [];

    public bool IsReady => Status == "ready";

    public bool HasFailed => Status is "failed" or "error";
}

public sealed record FlyCredentials(string Username, string Password);

public sealed record FlyLogEntry(DateTimeOffset? Timestamp, string Message, string? Level, string? Instance, string? Region);

/// <summary>An error the API returned: <see cref="StatusCode"/> and Fly's own message.</summary>
public sealed class FlyApiException(HttpStatusCode statusCode, string message) : Exception(message)
{
    public HttpStatusCode StatusCode { get; } = statusCode;
}

/// <summary>The Fly API calls the target makes. Tests use a fake.</summary>
public interface IFlyApi
{
    /// <summary>Null when the token works for the organization; otherwise why not.</summary>
    Task<string?> PingAsync(string org, CancellationToken ct);

    Task<IReadOnlyList<FlyApp>> ListAppsAsync(string org, CancellationToken ct);

    /// <summary>
    /// The app, or null when no app has the name. <paramref name="elsewhere"/> is true when the
    /// name is taken by an app the token can't see (app names are global).
    /// </summary>
    Task<(FlyApp? App, bool Elsewhere)> FindAppAsync(string name, CancellationToken ct);

    Task<FlyApp> CreateAppAsync(string name, string org, CancellationToken ct);

    /// <summary>Deletes the app with its Machines, volumes, IPs and certificates.</summary>
    Task DeleteAppAsync(string name, CancellationToken ct);

    /// <summary>The app's Machines that aren't destroyed.</summary>
    Task<IReadOnlyList<FlyMachine>> ListMachinesAsync(string app, CancellationToken ct);

    Task<FlyMachine?> GetMachineAsync(string app, string id, CancellationToken ct);

    /// <summary>POST /apps/{app}/machines with <c>{ region, config, min_secrets_version }</c>.</summary>
    Task<FlyMachine> CreateMachineAsync(string app, JsonObject body, CancellationToken ct);

    /// <summary>POST /apps/{app}/machines/{id} with <c>{ config, min_secrets_version }</c>: replaces the config and restarts it.</summary>
    Task<FlyMachine> UpdateMachineAsync(string app, string id, JsonObject body, CancellationToken ct);

    Task DestroyMachineAsync(string app, string id, CancellationToken ct);

    Task<IReadOnlyList<FlyVolume>> ListVolumesAsync(string app, CancellationToken ct);

    Task<FlyVolume> CreateVolumeAsync(string app, string name, string region, int sizeGB, CancellationToken ct);

    Task ExtendVolumeAsync(string app, string id, int sizeGB, CancellationToken ct);

    Task<FlySecrets> ListSecretsAsync(string app, CancellationToken ct);

    /// <summary>Sets the secrets with a value and deletes the ones with null. Returns the new secrets version.</summary>
    Task<ulong> UpdateSecretsAsync(string app, IReadOnlyDictionary<string, string?> values, CancellationToken ct);

    Task<IReadOnlyList<FlyIp>> ListIpsAsync(string app, CancellationToken ct);

    Task AssignIpAsync(string app, string type, string org, CancellationToken ct);

    Task<IReadOnlyList<FlyCertificate>> ListCertificatesAsync(string app, CancellationToken ct);

    /// <summary>Adds a hostname and starts Let's Encrypt issuance for it.</summary>
    Task AddCertificateAsync(string app, string hostname, CancellationToken ct);

    Task<IReadOnlyList<FlyPostgres>> ListPostgresAsync(string org, CancellationToken ct);

    Task<FlyPostgres?> GetPostgresAsync(string id, CancellationToken ct);

    Task<FlyPostgres> CreatePostgresAsync(JsonObject body, CancellationToken ct);

    Task<IReadOnlyList<string>> ListPostgresDatabasesAsync(string id, CancellationToken ct);

    Task CreatePostgresDatabaseAsync(string id, string name, CancellationToken ct);

    Task<FlyCredentials> GetPostgresCredentialsAsync(string id, string username, CancellationToken ct);

    /// <summary>Records that an app uses the cluster, as <c>fly mpg attach</c> does. Idempotent.</summary>
    Task AttachPostgresAsync(string id, string app, CancellationToken ct);

    Task DeletePostgresAsync(string id, CancellationToken ct);

    /// <summary>A page of an app's logs, from <paramref name="nextToken"/> (empty for the latest), and the token for the next page.</summary>
    Task<(IReadOnlyList<FlyLogEntry> Entries, string NextToken)> GetLogsAsync(string app, string nextToken, CancellationToken ct);
}

/// <summary><see cref="IFlyApi"/> over HTTPS, authenticated with a Fly API token.</summary>
public sealed class FlyApi : IFlyApi, IDisposable
{
    public static readonly Uri DefaultMachinesAddress = new("https://api.machines.dev/v1/");

    public static readonly Uri DefaultPlatformAddress = new("https://api.fly.io/");

    private readonly HttpClient _http;
    private readonly Uri _machines;
    private readonly Uri _platform;

    public FlyApi(string token, HttpMessageHandler? handler = null, Uri? machinesAddress = null, Uri? platformAddress = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(100);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", AuthorizationHeader(token));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("deployify-target-fly", "1.0"));
        _machines = machinesAddress ?? DefaultMachinesAddress;
        _platform = platformAddress ?? DefaultPlatformAddress;
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// The Authorization header for a token: macaroon tokens (<c>fm1_…</c>, <c>fm2_…</c>, what
    /// <c>fly tokens create</c> prints) use the <c>FlyV1</c> scheme, older tokens <c>Bearer</c>.
    /// A token that already starts with its scheme is used as it is.
    /// </summary>
    public static string AuthorizationHeader(string token)
    {
        token = token.Trim();
        if (token.StartsWith("FlyV1 ", StringComparison.Ordinal) || token.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return token;
        }

        return token.StartsWith("fm1", StringComparison.Ordinal) || token.StartsWith("fm2", StringComparison.Ordinal)
            ? "FlyV1 " + token
            : "Bearer " + token;
    }

    /// <summary>The token without its scheme, as registry.fly.io takes it for a password.</summary>
    public static string BareToken(string token)
    {
        token = token.Trim();
        foreach (var scheme in new[] { "FlyV1 ", "Bearer " })
        {
            if (token.StartsWith(scheme, StringComparison.Ordinal))
            {
                return token[scheme.Length..].Trim();
            }
        }

        return token;
    }

    public async Task<string?> PingAsync(string org, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Get, $"apps?org_slug={E(org)}&limit=1", null, ct);
            return null;
        }
        catch (FlyApiException ex)
        {
            return ex.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Fly rejected the API token (401). Check it and that it hasn't expired.",
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
                    $"The API token can't see organization '{org}'. Check TargetConfig.fly.Org, or create a token for it with `fly tokens create org -o {org}`.",
                _ => ex.Message
            };
        }
        catch (HttpRequestException ex)
        {
            return $"Couldn't reach the Fly Machines API: {ex.Message}";
        }
    }

    public async Task<IReadOnlyList<FlyApp>> ListAppsAsync(string org, CancellationToken ct)
    {
        var apps = new List<FlyApp>();
        string? cursor = null;
        while (true)
        {
            var page = await SendAsync(HttpMethod.Get,
                $"apps?org_slug={E(org)}&limit=1000{(cursor is null ? "" : "&cursor=" + E(cursor))}", null, ct);
            apps.AddRange((page?["apps"]?.AsArray() ?? []).Select(ReadApp).OfType<FlyApp>());
            var next = Str(page?["next_cursor"]);
            if (string.IsNullOrEmpty(next) || next == cursor)
            {
                return apps;
            }

            cursor = next;
        }
    }

    public async Task<(FlyApp? App, bool Elsewhere)> FindAppAsync(string name, CancellationToken ct)
    {
        try
        {
            return (ReadApp(await SendAsync(HttpMethod.Get, $"apps/{E(name)}", null, ct)), false);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return (null, false);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // The name is taken by an app in an organization the token can't see.
            return (null, true);
        }
    }

    public async Task<FlyApp> CreateAppAsync(string name, string org, CancellationToken ct)
    {
        var created = await SendAsync(HttpMethod.Post, "apps?wait=true", new JsonObject { ["name"] = name, ["org_slug"] = org }, ct);
        return ReadApp(created) ?? new FlyApp("", name, "pending", org);
    }

    public async Task DeleteAppAsync(string name, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"apps/{E(name)}", null, ct);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<IReadOnlyList<FlyMachine>> ListMachinesAsync(string app, CancellationToken ct)
        => [.. ((await SendAsync(HttpMethod.Get, $"apps/{E(app)}/machines", null, ct))?.AsArray() ?? [])
            .Select(ReadMachine).OfType<FlyMachine>().Where(m => !m.IsGone)];

    public async Task<FlyMachine?> GetMachineAsync(string app, string id, CancellationToken ct)
    {
        try
        {
            return ReadMachine(await SendAsync(HttpMethod.Get, $"apps/{E(app)}/machines/{E(id)}", null, ct));
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<FlyMachine> CreateMachineAsync(string app, JsonObject body, CancellationToken ct)
        => ReadMachine(await SendAsync(HttpMethod.Post, $"apps/{E(app)}/machines", body, ct))
           ?? throw new InvalidOperationException("Fly created the Machine but returned none.");

    public async Task<FlyMachine> UpdateMachineAsync(string app, string id, JsonObject body, CancellationToken ct)
        => ReadMachine(await SendAsync(HttpMethod.Post, $"apps/{E(app)}/machines/{E(id)}", body, ct))
           ?? throw new InvalidOperationException("Fly updated the Machine but returned none.");

    public async Task DestroyMachineAsync(string app, string id, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"apps/{E(app)}/machines/{E(id)}?force=true", null, ct);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<IReadOnlyList<FlyVolume>> ListVolumesAsync(string app, CancellationToken ct)
        => [.. ((await SendAsync(HttpMethod.Get, $"apps/{E(app)}/volumes", null, ct))?.AsArray() ?? [])
            .Select(ReadVolume).OfType<FlyVolume>().Where(v => v.State is not ("destroyed" or "pending_destroy" or "destroying"))];

    public async Task<FlyVolume> CreateVolumeAsync(string app, string name, string region, int sizeGB, CancellationToken ct)
        => ReadVolume(await SendAsync(HttpMethod.Post, $"apps/{E(app)}/volumes",
               new JsonObject { ["name"] = name, ["region"] = region, ["size_gb"] = sizeGB, ["encrypted"] = true }, ct))
           ?? throw new InvalidOperationException("Fly created the volume but returned none.");

    public Task ExtendVolumeAsync(string app, string id, int sizeGB, CancellationToken ct)
        => SendAsync(HttpMethod.Put, $"apps/{E(app)}/volumes/{E(id)}/extend", new JsonObject { ["size_gb"] = sizeGB }, ct);

    public async Task<FlySecrets> ListSecretsAsync(string app, CancellationToken ct)
    {
        JsonNode? result;
        var known = true;
        try
        {
            result = await SendAsync(HttpMethod.Get, $"apps/{E(app)}/secrets?show_secrets=true", null, ct);
        }
        catch (FlyApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            // A token that may set secrets but not read them back: names only.
            result = await SendAsync(HttpMethod.Get, $"apps/{E(app)}/secrets", null, ct);
            known = false;
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var secret in result?["secrets"]?.AsArray() ?? [])
        {
            if (Str(secret?["name"]) is { } name)
            {
                var value = Str(secret!["value"]);
                values[name] = value;
                known &= value is not null;
            }
        }

        return new FlySecrets(values, known);
    }

    public async Task<ulong> UpdateSecretsAsync(string app, IReadOnlyDictionary<string, string?> values, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["values"] = new JsonObject([.. values.OrderBy(v => v.Key, StringComparer.Ordinal)
                .Select(v => KeyValuePair.Create(v.Key, v.Value is null ? null : (JsonNode?)JsonValue.Create(v.Value)))])
        };
        var result = await SendAsync(HttpMethod.Post, $"apps/{E(app)}/secrets", body, ct);
        return result?["version"] is JsonValue v && v.TryGetValue<ulong>(out var version) ? version : 0;
    }

    public async Task<IReadOnlyList<FlyIp>> ListIpsAsync(string app, CancellationToken ct)
        => [.. ((await SendAsync(HttpMethod.Get, $"apps/{E(app)}/ip_assignments", null, ct))?["ips"]?.AsArray() ?? [])
            .Select(ReadIp).OfType<FlyIp>()];

    public Task AssignIpAsync(string app, string type, string org, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"apps/{E(app)}/ip_assignments", new JsonObject { ["type"] = type, ["org_slug"] = org }, ct);

    public async Task<IReadOnlyList<FlyCertificate>> ListCertificatesAsync(string app, CancellationToken ct)
    {
        var certificates = new List<FlyCertificate>();
        string? cursor = null;
        while (true)
        {
            var page = await SendAsync(HttpMethod.Get,
                $"apps/{E(app)}/certificates?limit=100{(cursor is null ? "" : "&cursor=" + E(cursor))}", null, ct);
            certificates.AddRange((page?["certificates"]?.AsArray() ?? [])
                .Select(c => Str(c?["hostname"]) is { } host ? new FlyCertificate(host, Str(c!["status"]) ?? "") : null)
                .OfType<FlyCertificate>());
            var next = Str(page?["next_cursor"]);
            if (string.IsNullOrEmpty(next) || next == cursor)
            {
                return certificates;
            }

            cursor = next;
        }
    }

    public Task AddCertificateAsync(string app, string hostname, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"apps/{E(app)}/certificates/acme", new JsonObject { ["hostname"] = hostname }, ct);

    public async Task<IReadOnlyList<FlyPostgres>> ListPostgresAsync(string org, CancellationToken ct)
        => [.. ((await SendAsync(HttpMethod.Get, $"postgres?org_slug={E(org)}", null, ct))?["data"]?.AsArray() ?? [])
            .Select(ReadPostgres).OfType<FlyPostgres>()];

    public async Task<FlyPostgres?> GetPostgresAsync(string id, CancellationToken ct)
    {
        try
        {
            return ReadPostgres((await SendAsync(HttpMethod.Get, $"postgres/{E(id)}", null, ct))?["data"]);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<FlyPostgres> CreatePostgresAsync(JsonObject body, CancellationToken ct)
        => ReadPostgres((await SendAsync(HttpMethod.Post, "postgres", body, ct))?["data"])
           ?? throw new InvalidOperationException("Fly created the Managed Postgres cluster but returned none.");

    public async Task<IReadOnlyList<string>> ListPostgresDatabasesAsync(string id, CancellationToken ct)
        => [.. ((await SendAsync(HttpMethod.Get, $"postgres/{E(id)}/databases", null, ct))?["data"]?.AsArray() ?? [])
            .Select(d => Str(d?["name"])).OfType<string>()];

    public Task CreatePostgresDatabaseAsync(string id, string name, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"postgres/{E(id)}/databases", new JsonObject { ["name"] = name }, ct);

    public async Task<FlyCredentials> GetPostgresCredentialsAsync(string id, string username, CancellationToken ct)
    {
        var data = (await SendAsync(HttpMethod.Get, $"postgres/{E(id)}/users/{E(username)}/credentials", null, ct))?["data"];
        return new FlyCredentials(Str(data?["username"]) ?? username,
            Str(data?["password"]) ?? throw new InvalidOperationException($"Fly returned no password for '{username}'."));
    }

    public Task AttachPostgresAsync(string id, string app, CancellationToken ct)
        => SendAsync(HttpMethod.Post, $"postgres/{E(id)}/attachments", new JsonObject { ["app_name"] = app }, ct);

    public async Task DeletePostgresAsync(string id, CancellationToken ct)
    {
        try
        {
            await SendAsync(HttpMethod.Delete, $"postgres/{E(id)}", null, ct);
        }
        catch (FlyApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }

    public async Task<(IReadOnlyList<FlyLogEntry> Entries, string NextToken)> GetLogsAsync(string app, string nextToken, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get,
            new Uri(_platform, $"api/v1/apps/{E(app)}/logs?next_token={E(nextToken)}"), null, ct);
        var entries = (result?["data"]?.AsArray() ?? [])
            .Select(d => d?["attributes"])
            .OfType<JsonObject>()
            .Select(a =>
            {
                var meta = Field(a, "meta");
                return new FlyLogEntry(
                    Time(Field(a, "timestamp")),
                    Str(Field(a, "message")) ?? "",
                    Str(Field(a, "level")),
                    Str(Field(a, "instance")) ?? Str(meta is JsonObject mo ? Field(mo, "instance") : null),
                    Str(Field(a, "region")) ?? Str(meta is JsonObject mr ? Field(mr, "region") : null));
            })
            .ToList();
        return (entries, Str(result?["meta"]?["next_token"]) ?? nextToken);
    }

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
        => SendAsync(method, new Uri(_machines, path), body, ct);

    private async Task<JsonNode?> SendAsync(HttpMethod method, Uri uri, JsonNode? body, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var response = await _http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);

            // Rate limited, or a gateway hiccup on a read: wait and try again, a few times.
            var retry = response.StatusCode == HttpStatusCode.TooManyRequests ||
                        (method == HttpMethod.Get && (int)response.StatusCode is 502 or 503 or 504);
            if (retry && attempt < 4)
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
                    var error = JsonNode.Parse(text);
                    message = Str(error?["error"]) ?? Str(error?["message"]) ?? Str(error?["errors"]?[0]?["detail"]) ?? text;
                }
                catch (JsonException)
                {
                }

                throw new FlyApiException(response.StatusCode,
                    $"Fly API {method} {uri.AbsolutePath} failed ({(int)response.StatusCode}): {message}");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    private static string E(string value) => Uri.EscapeDataString(value);

    /// <summary>A string, or a number as its JSON text; null for anything else.</summary>
    internal static string? Str(JsonNode? node)
        => node is JsonValue v
            ? v.TryGetValue<string>(out var s) ? s : v.GetValueKind() == JsonValueKind.Number ? v.ToJsonString() : null
            : null;

    private static int Int(JsonNode? node, int fallback)
        => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : int.TryParse(Str(node), out var p) ? p : fallback;

    /// <summary>A property by name, ignoring case: the logs API isn't consistent about it.</summary>
    private static JsonNode? Field(JsonObject obj, string name)
        => obj.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static DateTimeOffset? Time(JsonNode? node)
        => Str(node) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    internal static FlyApp? ReadApp(JsonNode? a)
        => Str(a?["name"]) is not { } name
            ? null
            : new FlyApp(Str(a!["id"]) ?? name, name, Str(a["status"]) ?? "", Str(a["organization"]?["slug"]));

    internal static FlyMachine? ReadMachine(JsonNode? m)
    {
        if (Str(m?["id"]) is not { } id)
        {
            return null;
        }

        int? exitCode = null;
        foreach (var e in m!["events"]?.AsArray() ?? [])
        {
            // Events are newest first; the first exit is the last one.
            if (Str(e?["type"]) == "exit" && e!["request"]?["exit_event"]?["exit_code"] is JsonValue code && code.TryGetValue<int>(out var c))
            {
                exitCode = c;
                break;
            }
        }

        return new FlyMachine
        {
            Id = id,
            Name = Str(m["name"]) ?? "",
            State = Str(m["state"]) ?? "",
            Region = Str(m["region"]) ?? "",
            InstanceId = Str(m["instance_id"]) ?? "",
            Config = m["config"]?.DeepClone() as JsonObject,
            Checks = [.. (m["checks"]?.AsArray() ?? [])
                .Select(c => Str(c?["name"]) is { } name ? new FlyCheckStatus(name, Str(c!["status"]) ?? "", Str(c["output"])) : null)
                .OfType<FlyCheckStatus>()],
            LastExitCode = exitCode
        };
    }

    private static FlyVolume? ReadVolume(JsonNode? v)
        => Str(v?["id"]) is not { } id
            ? null
            : new FlyVolume(id, Str(v!["name"]) ?? "", Str(v["region"]) ?? "", Int(v["size_gb"], 0),
                Str(v["attached_machine_id"]) is { Length: > 0 } machine ? machine : null, Str(v["state"]) ?? "");

    private static FlyIp? ReadIp(JsonNode? ip)
    {
        if (Str(ip?["ip"]) is not { } address)
        {
            return null;
        }

        var type = ip!["egress"] is JsonValue eg && eg.TryGetValue<bool>(out var egress) && egress ? "egress"
            : address.StartsWith("fdaa:", StringComparison.OrdinalIgnoreCase) ? "private_v6"
            : ip["shared"] is JsonValue sh && sh.TryGetValue<bool>(out var shared) && shared ? "shared_v4"
            : address.Contains(':') ? "v6"
            : "v4";
        return new FlyIp(address, type);
    }

    internal static FlyPostgres? ReadPostgres(JsonNode? p)
    {
        if (Str(p?["id"]) is not { } id)
        {
            return null;
        }

        var primary = p!["endpoints"]?["primary"];
        return new FlyPostgres
        {
            Id = id,
            Name = Str(p["name"]) ?? "",
            Status = Str(p["status"]) ?? "",
            Region = Str(p["region"]),
            Plan = Str(p["plan"]),
            PgMajorVersion = Str(p["pg_major_version"]),
            OrgSlug = Str(p["organization"]?["slug"]),
            DirectHost = Str(primary?["direct"]?["host"]) is { Length: > 0 } dh ? dh : null,
            DirectPort = Int(primary?["direct"]?["port"], 5432),
            PoolerHost = Str(primary?["pooler"]?["host"]) is { Length: > 0 } ph ? ph : null,
            PoolerPort = Int(primary?["pooler"]?["port"], 5432),
            AttachedApps = [.. (p["attached_apps"]?.AsArray() ?? []).Select(a => Str(a?["name"])).OfType<string>()]
        };
    }
}
