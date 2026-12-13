using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Core.State;

/// <summary>
/// When an environment with a <see cref="EnvironmentConfig.Ttl"/> was last deployed, kept in its
/// state as <c>{prefix}/{env}/expiry.json</c>. The record is what lets <c>deployify env
/// expire</c> find a PR environment that only ever existed in a CI run: the state file on disk
/// doesn't list it, but the state backend does, with the environment it extends.
/// </summary>
/// <param name="Environment">The environment's name.</param>
/// <param name="Extends">The environment it extends, to rebuild its settings from; null when it extends none.</param>
/// <param name="LastDeployAt">When it was last deployed (or promoted to, or rolled back).</param>
public sealed record ExpiryRecord(
    [property: JsonPropertyName("environment")] string Environment,
    [property: JsonPropertyName("extends")] string? Extends,
    [property: JsonPropertyName("lastDeployAt")] DateTimeOffset LastDeployAt);

public static class EnvironmentExpiry
{
    public const string FileName = "expiry.json";

    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    public static string Key(StateSession state) => state.Root + FileName;

    /// <summary>
    /// Reads a TTL: a whole number followed by <c>m</c>, <c>h</c>, <c>d</c> or <c>w</c>. Null, an
    /// empty value and <c>never</c> are no TTL. Returns false, with a message, for anything else.
    /// </summary>
    public static bool TryParseTtl(string? text, out TimeSpan? ttl, out string? error)
    {
        ttl = null;
        error = null;
        var value = text?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value == "never")
        {
            return true;
        }

        if (value.Length >= 2 &&
            long.TryParse(value[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount) &&
            amount > 0 && amount <= 100_000)
        {
            ttl = value[^1] switch
            {
                'm' => TimeSpan.FromMinutes(amount),
                'h' => TimeSpan.FromHours(amount),
                'd' => TimeSpan.FromDays(amount),
                'w' => TimeSpan.FromDays(7 * amount),
                _ => null
            };
        }

        if (ttl is null)
        {
            error = $"Ttl '{text}' isn't a duration: use a whole number with m, h, d or w (such as 72h or 7d), or 'never'.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// True when the environment sets its <see cref="EnvironmentConfig.Ttl"/> itself rather than
    /// only inheriting one: it extends nothing, or its own layer in the state file names
    /// <c>ttl</c>. <c>env expire</c> expires an environment the state file lists only when this is
    /// true, so a <c>ttl</c> on a shared base reaches the PR environments made from it, never the
    /// long-lived environments that happen to extend it too.
    /// </summary>
    public static bool SetsOwnTtl(EnvironmentConfig config)
        => config.Extends is null ||
           (config.Loaded is { } loaded && EnvironmentInheritance.FindKey(loaded.Own, nameof(EnvironmentConfig.Ttl)) is not null);

    /// <summary>The environment's TTL; throws for one that can't be read.</summary>
    public static TimeSpan? TtlOf(EnvironmentConfig config)
        => TryParseTtl(config.Ttl, out var ttl, out var error) ? ttl : throw new InvalidOperationException(error);

    /// <summary>
    /// Records a deploy at <paramref name="now"/> when the environment has a TTL. An environment
    /// without one writes nothing; <c>env expire</c> reads the TTL from the settings when it runs,
    /// so a record left from a TTL that was since removed never expires anything.
    /// </summary>
    public static async Task TouchAsync(StateSession state, EnvironmentConfig config, string environment, DateTimeOffset now,
        CancellationToken ct = default)
    {
        if (TtlOf(config) is null)
        {
            return;
        }

        var record = new ExpiryRecord(environment, string.IsNullOrWhiteSpace(config.Extends) ? null : config.Extends, now);
        await state.PutAsync(Key(state), _ => JsonSerializer.SerializeToUtf8Bytes(record, s_json), ct);
    }

    /// <summary>Removes the record, after the environment was destroyed.</summary>
    public static Task DeleteAsync(StateSession state, CancellationToken ct = default)
        => state.Backend.DeleteAsync(Key(state), expectedETag: null, ct);

    /// <summary>
    /// Every expiry record in <paramref name="backend"/> under <paramref name="prefix"/> (the state
    /// config's <c>Prefix</c>), with its key. Records that can't be read are reported through
    /// <paramref name="onWarning"/> and skipped.
    /// </summary>
    public static async Task<IReadOnlyList<(ExpiryRecord Record, string Key)>> ListAsync(
        IStateBackend backend, string? prefix, Action<string>? onWarning = null, CancellationToken ct = default)
    {
        var root = string.IsNullOrWhiteSpace(prefix) ? "" : prefix.Trim('/') + "/";
        var found = new List<(ExpiryRecord, string)>();
        foreach (var key in await backend.ListAsync(root, ct))
        {
            // {prefix}{env}/expiry.json, nothing deeper.
            var rest = key[root.Length..];
            if (!rest.EndsWith("/" + FileName, StringComparison.Ordinal) || rest.Count(c => c == '/') != 1)
            {
                continue;
            }

            if (await backend.ReadAsync(key, ct) is not { } blob)
            {
                continue;
            }

            try
            {
                if (JsonSerializer.Deserialize<ExpiryRecord>(blob.Data) is { Environment.Length: > 0 } record &&
                    record.Environment == rest[..rest.IndexOf('/')])
                {
                    found.Add((record, key));
                }
                else
                {
                    onWarning?.Invoke($"Skipped {key} in {backend.Description}: it doesn't name its environment.");
                }
            }
            catch (JsonException ex)
            {
                onWarning?.Invoke($"Skipped {key} in {backend.Description}: {ex.Message}");
            }
        }

        return found;
    }

    /// <summary>A duration for people: <c>2d 3h</c>, <c>45m</c>, <c>under a minute</c>.</summary>
    public static string Describe(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1))
        {
            return "under a minute";
        }

        var parts = new List<string>();
        if (span.Days > 0)
        {
            parts.Add($"{span.Days}d");
        }

        if (span.Hours > 0)
        {
            parts.Add($"{span.Hours}h");
        }

        if (span.Days == 0 && span.Minutes > 0)
        {
            parts.Add($"{span.Minutes}m");
        }

        return string.Join(' ', parts);
    }
}
