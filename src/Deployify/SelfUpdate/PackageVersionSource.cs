using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.SelfUpdate;

/// <summary>
/// Lists the published versions of a package from a NuGet feed: a v3 feed's service index
/// (https://api.nuget.org/v3/index.json by default), or a local folder of .nupkg files.
/// </summary>
/// <remarks>
/// Unlisted versions are left out: unlisting is how a broken or vulnerable release is pulled, and
/// <c>update --self</c> must not install one. Only a feed's registration resource says whether a
/// version is listed, so it is read when the feed has one; the flat container lists every version,
/// and is used only for a feed without registrations (a folder can't unlist anything).
/// </remarks>
internal sealed class PackageVersionSource(HttpClient? http = null)
{
    public const string DefaultSource = "https://api.nuget.org/v3/index.json";

    /// <summary>Overrides <see cref="DefaultSource"/>, like <c>--source</c>.</summary>
    public const string SourceVariable = "DEPLOYIFY_UPDATE_SOURCE";

    /// <summary>The registration resources, best first: the SemVer 2.0.0 ones list pre-releases like 1.0.0-beta.1+sha too.</summary>
    private static readonly string[] s_registrationTypes = ["RegistrationsBaseUrl/3.6.0", "RegistrationsBaseUrl/Versioned", "RegistrationsBaseUrl"];

    // Registrations on nuget.org are served gzipped.
    private static readonly HttpClient s_http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly HttpClient _http = http ?? s_http;

    public static string Resolve(string? source)
        => !string.IsNullOrWhiteSpace(source) ? source
            : Environment.GetEnvironmentVariable(SourceVariable) is { Length: > 0 } fromEnv ? fromEnv
            : DefaultSource;

    /// <summary>The listed versions of <paramref name="packageId"/> in <paramref name="source"/>; empty when it has none.</summary>
    /// <exception cref="SelfUpdateException">The feed couldn't be read.</exception>
    public async Task<IReadOnlyList<string>> GetVersionsAsync(string source, string packageId, CancellationToken ct)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri) || uri.IsFile)
        {
            return FromFolder(uri?.LocalPath ?? source, packageId);
        }

        try
        {
            var resources = await ResourcesAsync(uri, ct);
            if (s_registrationTypes.Select(t => resources.GetValueOrDefault(t)).FirstOrDefault(r => r is not null) is { } registrations)
            {
                return await ListedVersionsAsync(registrations, packageId, ct);
            }

            var flat = resources.GetValueOrDefault("PackageBaseAddress/3.0.0")
                ?? throw new SelfUpdateException($"{source} isn't a NuGet v3 feed: its service index has no PackageBaseAddress resource.");
            return await AllVersionsAsync(flat, packageId, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new SelfUpdateException($"Couldn't read the versions of {packageId} from {source}: {ex.Message}", ex);
        }
    }

    /// <summary>The service index's resources by type, each address with a trailing slash. The first of a type wins.</summary>
    private async Task<Dictionary<string, Uri>> ResourcesAsync(Uri serviceIndex, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(serviceIndex, ct)
            ?? throw new SelfUpdateException($"{serviceIndex} isn't a NuGet v3 feed: it has no service index.");
        var resources = new Dictionary<string, Uri>(StringComparer.Ordinal);
        if (doc.RootElement.TryGetProperty("resources", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var resource in list.EnumerateArray())
            {
                if (resource.TryGetProperty("@type", out var type) && type.GetString() is { } t &&
                    resource.TryGetProperty("@id", out var id) && id.GetString() is { } address)
                {
                    resources.TryAdd(t, new Uri(address.EndsWith('/') ? address : address + "/"));
                }
            }
        }

        return resources;
    }

    /// <summary>
    /// The listed versions, from the package's registration index. Its pages hold their versions
    /// inline (small packages) or at the page's own address.
    /// </summary>
    private async Task<List<string>> ListedVersionsAsync(Uri registrations, string packageId, CancellationToken ct)
    {
        using var index = await GetJsonAsync(new Uri(registrations, $"{packageId.ToLowerInvariant()}/index.json"), ct);
        if (index is null)
        {
            return [];
        }

        var versions = new List<string>();
        foreach (var page in Array(index.RootElement, "items"))
        {
            if (page.TryGetProperty("items", out _))
            {
                Collect(page);
            }
            else if (page.TryGetProperty("@id", out var pageId) && pageId.GetString() is { } address)
            {
                using var fetched = await GetJsonAsync(new Uri(address), ct)
                    ?? throw new SelfUpdateException($"The registration page {address} of {packageId} is missing.");
                Collect(fetched.RootElement);
            }
        }

        return versions;

        void Collect(JsonElement page)
        {
            foreach (var leaf in Array(page, "items"))
            {
                // "listed" is left out for a listed version; only an unlisted one says false.
                if (leaf.TryGetProperty("catalogEntry", out var entry) && entry.ValueKind == JsonValueKind.Object &&
                    entry.TryGetProperty("version", out var version) && version.GetString() is { } v &&
                    !(entry.TryGetProperty("listed", out var listed) && listed.ValueKind == JsonValueKind.False))
                {
                    versions.Add(v);
                }
            }
        }
    }

    /// <summary>Every version, unlisted ones included, from the flat container.</summary>
    private async Task<List<string>> AllVersionsAsync(Uri flatContainer, string packageId, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(new Uri(flatContainer, $"{packageId.ToLowerInvariant()}/index.json"), ct);
        return doc is null ? [] : [.. Array(doc.RootElement, "versions").Select(v => v.GetString()).OfType<string>()];
    }

    /// <summary>The document at <paramref name="uri"/>, or null when it is 404.</summary>
    private async Task<JsonDocument?> GetJsonAsync(Uri uri, CancellationToken ct)
    {
        using var response = await _http.GetAsync(uri, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private static IEnumerable<JsonElement> Array(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray()
            : [];

    private static List<string> FromFolder(string folder, string packageId)
    {
        if (!Directory.Exists(folder))
        {
            throw new SelfUpdateException($"The package source {folder} is neither an http(s) feed nor a folder.");
        }

        var prefix = packageId + ".";
        return [.. Directory.EnumerateFiles(folder, "*.nupkg")
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !n.EndsWith(".symbols", StringComparison.OrdinalIgnoreCase))
            .Select(n => n[prefix.Length..])
            .Where(v => v.Length > 0 && char.IsAsciiDigit(v[0]))];
    }
}

internal sealed class SelfUpdateException(string message, Exception? inner = null) : Exception(message, inner);
