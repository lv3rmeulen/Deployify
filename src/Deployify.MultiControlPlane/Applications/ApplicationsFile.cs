using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;
using Deployify.MultiControlPlane.Options;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>
/// The applications that were added on the pages, kept in
/// <see cref="MultiControlPlaneOptions.ApplicationsFile"/>. Those in the app's own settings aren't in
/// it: the app can't change its settings, and they stay the same wherever it is deployed.
/// </summary>
public sealed class ApplicationsFile(string path)
{
    private const int CurrentFormat = 1;

    private static readonly JsonSerializerOptions s_json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // EnvironmentPolicy.IsViewOnly follows from the rules; it isn't one.
        IgnoreReadOnlyProperties = true,
        // Keeps the dictionaries that ignore case in names.
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
        // A misspelled rule must not be read as no rule.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string Path { get; } = path;

    /// <summary>The applications by ID; empty when there is no file. Throws when the file isn't right, rather than leave some out.</summary>
    public IReadOnlyDictionary<string, ApplicationOptions> Read()
    {
        if (!File.Exists(Path))
        {
            return new Dictionary<string, ApplicationOptions>();
        }

        try
        {
            var content = JsonSerializer.Deserialize<Content>(File.ReadAllBytes(Path), s_json) ?? new Content();
            return content.FormatVersion > CurrentFormat
                ? throw new InvalidOperationException($"{Path} was written by a newer control plane (format {content.FormatVersion}); upgrade this one to read it.")
                : content.Applications;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{Path}, which has the applications that were added on the pages, can't be read: {ex.Message}", ex);
        }
    }

    public async Task WriteAsync(IReadOnlyDictionary<string, ApplicationOptions> applications, CancellationToken ct = default)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        var content = new Content { Applications = new SortedDictionary<string, ApplicationOptions>(new Dictionary<string, ApplicationOptions>(applications), StringComparer.OrdinalIgnoreCase) };
        var temporary = Path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(content, s_json), ct);
            await FileReplace.ReplaceAsync(temporary, Path, ct);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>A copy that can be changed without changing <paramref name="application"/>.</summary>
    public static ApplicationOptions Copy(ApplicationOptions application)
        => JsonSerializer.Deserialize<ApplicationOptions>(JsonSerializer.SerializeToUtf8Bytes(application, s_json), s_json)!;

    private sealed class Content
    {
        public int FormatVersion { get; set; } = CurrentFormat;

        public SortedDictionary<string, ApplicationOptions> Applications { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
