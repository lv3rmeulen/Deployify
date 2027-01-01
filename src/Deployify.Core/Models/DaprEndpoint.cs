using System;
using System.Collections.Generic;
using System.Linq;

namespace Deployify.Core.Models;

/// <summary>Which of an app's endpoints its Dapr sidecar calls, and over which protocol. The same on every target.</summary>
/// <param name="Port">The container port, or null when the app listens on none.</param>
/// <param name="Protocol">What daprd calls the protocol (<c>grpc</c>, <c>https</c>, …); null for HTTP, its default.</param>
public sealed record DaprEndpoint(int? Port, string? Protocol)
{
    /// <summary>
    /// The port is the endpoint the AppHost's Dapr <c>AppPort</c> names, or else the first HTTP endpoint that
    /// fits its <c>AppProtocol</c>, or else the first HTTP endpoint. Without an <c>AppProtocol</c>, an endpoint
    /// with transport <c>http2</c> is a gRPC one. An <c>AppPort</c> that no endpoint listens on is a launch
    /// profile's port, which the container doesn't have; it only counts for an app without HTTP endpoints.
    /// </summary>
    /// <param name="port">The container port of one of the resource's bindings, by name.</param>
    public static DaprEndpoint For(AspireResource resource, Func<string, int> port)
    {
        var wanted = resource.DaprAppProtocol?.Trim().ToLowerInvariant() is { Length: > 0 } protocol ? protocol : null;
        var bindings = resource.Bindings ?? [];
        var http = bindings.Where(b => b.Value.IsHttp).ToList();
        var chosen =
            First(bindings, b => resource.DaprAppPort is { } p && port(b.Key) == p)
            ?? wanted switch
            {
                "grpc" or "grpcs" or "h2c" => First(http, b => IsHttp2(b.Value)),
                "https" => First(http, b => string.Equals(b.Value.Scheme, "https", StringComparison.OrdinalIgnoreCase)),
                "http" => First(http, b => !IsHttp2(b.Value)),
                _ => null
            }
            ?? First(http, _ => true);

        return new DaprEndpoint(
            chosen is { } endpoint ? port(endpoint.Key) : resource.DaprAppPort,
            wanted switch
            {
                "http" => null,
                null => chosen is { } c && IsHttp2(c.Value) ? "grpc" : null,
                _ => wanted
            });
    }

    private static bool IsHttp2(AspireBinding binding) => string.Equals(binding.Transport, "http2", StringComparison.OrdinalIgnoreCase);

    private static KeyValuePair<string, AspireBinding>? First(
        IEnumerable<KeyValuePair<string, AspireBinding>> bindings, Func<KeyValuePair<string, AspireBinding>, bool> match)
    {
        foreach (var binding in bindings)
        {
            if (match(binding))
            {
                return binding;
            }
        }

        return null;
    }
}
