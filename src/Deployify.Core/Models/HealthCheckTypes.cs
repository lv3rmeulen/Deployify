using System;

namespace Deployify.Core.Models;

/// <summary>
/// The <c>healthCheckType</c> setting of the Nomad, Nomad + Consul and Kubernetes targets, read
/// strictly: a typo is an error, not a TCP check.
/// </summary>
public static class HealthCheckTypes
{
    public const string Tcp = "tcp";
    public const string Http = "http";
    public const string None = "none";

    /// <summary>
    /// <c>tcp</c>, <c>http</c> or <c>none</c>, in any case; unset means <c>tcp</c>. Anything else
    /// throws, so a typo such as <c>htpp</c> doesn't quietly deploy without the check that was meant.
    /// </summary>
    public static string Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or Tcp => Tcp,
        Http => Http,
        None => None,
        _ => throw new FormatException($"healthCheckType must be tcp, http or none, not '{value}'.")
    };

    /// <summary>
    /// The check for one port: as <see cref="Parse"/> reads <paramref name="value"/>, except that a port that
    /// doesn't speak HTTP gets a TCP check instead of an HTTP one.
    /// </summary>
    public static string ForPort(string? value, bool isHttp)
        => Parse(value) is var type && type == Http && !isHttp ? Tcp : type;
}
