using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.State;

namespace Deployify.ControlPlane.Requests;

/// <summary>
/// Keeps requests in the target environment's state backend, one object per request, at
/// <c>{prefix}/{env}/control-plane/requests/{id}.json</c>. Every write is compare-and-swap, so a
/// decision never silently overwrites another made at the same time.
/// </summary>
public static class RequestStore
{
    /// <summary>How many lines of a run's output are kept with the request.</summary>
    public const int KeptLogLines = 500;

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static string Prefix(StateSession state) => state.Root + "control-plane/requests/";

    public static string Key(StateSession state, string id) => Prefix(state) + id + ".json";

    /// <summary>A new id that sorts by time: <c>20261204T175702Z-3f9c2e</c>.</summary>
    public static string NewId(DateTimeOffset now)
        => $"{now.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..6]}";

    public static async Task CreateAsync(StateSession state, DeploymentRequest request, CancellationToken ct = default)
        => await state.Backend.WriteAsync(Key(state, request.Id), Write(request), expectedETag: null, ct);

    public static async Task<DeploymentRequest?> ReadAsync(StateSession state, string id, CancellationToken ct = default)
        => await state.Backend.ReadAsync(Key(state, id), ct) is { } blob ? Read(blob.Data, Key(state, id)) : null;

    /// <summary>
    /// Applies <paramref name="change"/> to the stored request, re-reading and retrying when someone
    /// wrote it in between. <paramref name="change"/> returns null to leave it as it is. Returns the
    /// stored request, changed or not; null when there is none.
    /// </summary>
    public static async Task<DeploymentRequest?> UpdateAsync(StateSession state, string id,
        Func<DeploymentRequest, DeploymentRequest?> change, CancellationToken ct = default)
    {
        var key = Key(state, id);
        for (var attempt = 0; ; attempt++)
        {
            if (await state.Backend.ReadAsync(key, ct) is not { } blob)
            {
                return null;
            }

            var current = Read(blob.Data, key);
            if (change(current) is not { } next)
            {
                return current;
            }

            next = next with { Log = Trim(next.Log) };
            try
            {
                await state.Backend.WriteAsync(key, Write(next), blob.ETag, ct);
                return next;
            }
            catch (StateConflictException) when (attempt < 4)
            {
            }
        }
    }

    /// <summary>The newest <paramref name="limit"/> requests of the environment, newest first.</summary>
    public static async Task<IReadOnlyList<DeploymentRequest>> ListAsync(StateSession state, int limit, CancellationToken ct = default)
    {
        var keys = (await state.Backend.ListAsync(Prefix(state), ct))
            .Where(k => k.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Reverse()
            .Take(limit);
        var requests = new List<DeploymentRequest>();
        foreach (var key in keys)
        {
            if (await state.Backend.ReadAsync(key, ct) is { } blob)
            {
                requests.Add(Read(blob.Data, key));
            }
        }

        return requests;
    }

    public static byte[] Write(DeploymentRequest request)
        => JsonSerializer.SerializeToUtf8Bytes(request with { Log = Trim(request.Log) }, Json);

    public static DeploymentRequest Read(byte[] data, string what)
    {
        DeploymentRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<DeploymentRequest>(data, Json);
        }
        catch (JsonException ex)
        {
            throw new StateFormatException($"Request '{what}' is not a valid control plane request: {ex.Message}", ex);
        }

        if (request is null)
        {
            throw new StateFormatException($"Request '{what}' is empty.");
        }

        if (request.FormatVersion > DeploymentRequest.CurrentFormat)
        {
            throw new StateFormatException(
                $"Request '{what}' was written by a newer control plane (format {request.FormatVersion}); upgrade this one to read it.");
        }

        return request;
    }

    private static IReadOnlyList<RunLine> Trim(IReadOnlyList<RunLine> log)
        => log.Count <= KeptLogLines ? log : [.. log.Skip(log.Count - KeptLogLines)];
}
