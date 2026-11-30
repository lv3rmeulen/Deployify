using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;

namespace Deployify.Target.Radius;

/// <summary>Runs the <c>rad</c> CLI and reads what it prints.</summary>
internal sealed class RadCli(IProcessRunner processes, RadiusTargetConfig cfg)
{
    public const string ContainerType = "Applications.Core/containers";
    public const string SecretStoreType = "Applications.Core/secretStores";

    public static string NotInstalled(string program)
        => $"Couldn't start '{program}'. Install the Radius CLI (https://docs.radapp.io/getting-started/) " +
           "and run 'rad init' or 'rad workspace create' so it knows your Radius control plane, " +
           "or set TargetConfig.radius.RadPath to its location.";

    /// <summary>Runs <c>rad</c> to completion. A non-zero exit code is returned, not thrown.</summary>
    public async Task<ProcessResult> RunAsync(
        IReadOnlyList<string> args, TimeSpan? timeout = null, bool sensitive = false,
        string? workingDirectory = null, CancellationToken ct = default)
    {
        try
        {
            return await processes.RunAsync(new ProcessSpec(cfg.RadPath, args)
            {
                Timeout = timeout ?? TimeSpan.FromMinutes(5),
                Sensitive = sensitive,
                WorkingDirectory = workingDirectory
            }, ct);
        }
        catch (ToolNotFoundException ex)
        {
            throw new InvalidOperationException(NotInstalled(cfg.RadPath), ex);
        }
    }

    /// <summary>Runs <c>rad</c> and throws with its error when it exits non-zero.</summary>
    public async Task<ProcessResult> RunCheckedAsync(
        string what, IReadOnlyList<string> args, TimeSpan? timeout = null, CancellationToken ct = default)
        => (await RunAsync(args, timeout, ct: ct)).EnsureSuccess(what);

    /// <summary>True when rad said the thing it was asked about isn't there.</summary>
    public static bool IsNotFound(ProcessResult result)
    {
        var text = result.ErrorOrOutput;
        return text.Contains("not found", StringComparison.OrdinalIgnoreCase)
               || text.Contains("could not be found", StringComparison.OrdinalIgnoreCase)
               || text.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
               || text.Contains("404", StringComparison.Ordinal);
    }

    /// <summary>Names of the containers in the application. Throws when rad can't be asked.</summary>
    public async Task<IReadOnlyList<string>> ListContainersAsync(CancellationToken ct)
    {
        var args = new List<string> { "resource", "list", ContainerType, "--application", cfg.EffectiveApplicationName };
        args.AddRange(cfg.Scope(withEnvironment: false));
        args.AddRange(["--output", "json"]);

        var result = await RunAsync(args, ct: ct);
        if (!result.Ok)
        {
            // An application that was never deployed has no containers.
            if (IsNotFound(result))
            {
                return [];
            }

            result.EnsureSuccess("rad resource list");
        }

        return [.. ParseList(result.Stdout).Select(ResourceName).OfType<string>().Order(StringComparer.Ordinal)];
    }

    /// <summary>The container's resource as JSON, or null when it doesn't exist.</summary>
    public async Task<JsonObject?> ShowContainerAsync(string name, CancellationToken ct)
    {
        var args = new List<string> { "resource", "show", ContainerType, name };
        args.AddRange(cfg.Scope(withEnvironment: false));
        args.AddRange(["--output", "json"]);

        var result = await RunAsync(args, ct: ct);
        if (!result.Ok)
        {
            if (IsNotFound(result))
            {
                return null;
            }

            result.EnsureSuccess($"rad resource show {name}");
        }

        try
        {
            return JsonNode.Parse(result.Stdout) as JsonObject
                   ?? throw new InvalidOperationException($"rad resource show {name} printed JSON that isn't an object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Couldn't read the output of rad resource show {name}: {ex.Message}", ex);
        }
    }

    /// <summary><c>rad resource list -o json</c> prints an array, or an object with a <c>value</c> array; accept both.</summary>
    internal static IReadOnlyList<JsonObject> ParseList(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Couldn't read the output of rad resource list: {ex.Message}", ex);
        }

        var array = node as JsonArray ?? (node as JsonObject)?["value"] as JsonArray;
        return array is null ? [] : [.. array.OfType<JsonObject>()];
    }

    /// <summary>The resource's name: its <c>name</c>, or the last segment of its <c>id</c>.</summary>
    internal static string? ResourceName(JsonObject resource)
    {
        if (resource["name"] is JsonValue name && name.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (resource["id"] is JsonValue id && id.TryGetValue<string>(out var path) && !string.IsNullOrEmpty(path))
        {
            return path[(path.LastIndexOf('/') + 1)..];
        }

        return null;
    }
}
