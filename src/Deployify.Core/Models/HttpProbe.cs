using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Deployify.Core.Models;

/// <summary>A <see cref="ResourceProbe"/> on the container port it calls.</summary>
/// <param name="Path">The path, starting with a slash.</param>
/// <param name="Https">The container itself speaks HTTPS on the port.</param>
public sealed record HttpProbe(string Type, int Port, string Path, bool Https, ResourceProbe Settings)
{
    public override string ToString() => $"{Type} {Path} on {Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The probes of a resource, for a target that knows its endpoints by their container port.</summary>
    /// <param name="port">The container port of one of the resource's endpoints.</param>
    public static IReadOnlyList<HttpProbe> Read(string service, AspireResource resource, Func<string, int> port)
        =>
        [
            .. ResourceProbe.Read(resource).Select(p => p.EndpointOf(resource) is { } endpoint
                ? new HttpProbe(p.Type, port(endpoint.Name), p.RootedPath(), endpoint.Https, p)
                : throw new InvalidOperationException(
                    $"The {p.Type} probe of '{service}' calls its endpoint '{p.Endpoint}', which isn't in the manifest."))
        ];
}

/// <summary>For platforms that check a service in one way only: which of its probes to use.</summary>
public static class HttpProbes
{
    private static readonly string[] s_gateOrder = [ResourceProbe.Readiness, ResourceProbe.Liveness, ResourceProbe.Startup];
    private static readonly string[] s_restartOrder = [ResourceProbe.Liveness, ResourceProbe.Readiness, ResourceProbe.Startup];

    /// <summary>
    /// The probe for a platform's only check. Readiness first, as the check decides whether a deploy is healthy.
    /// Where a failing check also restarts the app, liveness first: a readiness path usually checks a database
    /// too, and a database that is down would restart every instance.
    /// </summary>
    /// <param name="canCall">The probes the platform is able to call.</param>
    /// <param name="limits">What it can call, for the warning: "only calls …".</param>
    /// <param name="warn">Takes a warning when none of the probes can be used, or when a readiness path may restart the app.</param>
    public static HttpProbe? One(
        string service, IReadOnlyList<HttpProbe> probes, string platform, bool restarts, Func<HttpProbe, bool> canCall, string limits,
        Action<string> warn)
    {
        if (probes.Count == 0)
        {
            return null;
        }

        var order = restarts ? s_restartOrder : s_gateOrder;
        var probe = probes.Where(canCall).OrderBy(p => Array.IndexOf(order, p.Type)).FirstOrDefault();
        if (probe is null)
        {
            warn($"{service}: its health probes ({string.Join(", ", probes)}) are left out: {platform} only calls {limits}.");
        }
        else if (restarts && probe.Type == ResourceProbe.Readiness)
        {
            warn($"{service}: {platform} has one health check, which also restarts the app, so a failing {probe.Path} restarts it. " +
                 "If that path checks a database, add a liveness probe with one that doesn't.");
        }

        return probe;
    }

    /// <summary>The seconds a startup probe gives the service to start, or 0 without one.</summary>
    public static long StartSeconds(IReadOnlyList<HttpProbe> probes)
        => probes.Where(p => p.Type == ResourceProbe.Startup).Select(p => p.Settings.StartSeconds()).DefaultIfEmpty().Max();

    /// <summary>
    /// A shell command that makes the call from inside the container, for platforms whose health check is one: with
    /// curl, wget or bash, whichever the image has (.NET's default images only have bash). An image with a shell
    /// but none of them passes, since nothing can be checked there; one without a shell can't run it at all.
    /// </summary>
    public static string ShellCommand(HttpProbe probe)
    {
        var port = probe.Port.ToString(CultureInfo.InvariantCulture);
        var path = Encode(probe.Path);
        var url = $"{(probe.Https ? "https" : "http")}://127.0.0.1:{port}{path}";
        var command = new StringBuilder()
            .Append($"if command -v curl >/dev/null; then curl -fsSk -o /dev/null \"{url}\"; ")
            .Append($"elif command -v wget >/dev/null; then wget -q {(probe.Https ? "--no-check-certificate " : "")}-O /dev/null \"{url}\"; ");
        if (!probe.Https)
        {
            command.Append("elif command -v bash >/dev/null; then bash -c '")
                .Append($"exec 3<>/dev/tcp/127.0.0.1/{port} && ")
                .Append($"printf \"GET %s HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n\" \"{path}\" >&3 && ")
                .Append("read -r _ status _ <&3 && [ \"$status\" -ge 200 ] && [ \"$status\" -lt 400 ]'; ");
        }

        return command.Append("fi || exit 1").ToString();
    }

    /// <summary>The path with everything a shell could read as more than text percent-encoded.</summary>
    private static string Encode(string path)
        => string.Concat(Encoding.UTF8.GetBytes(path).Select(b =>
            char.IsAsciiLetterOrDigit((char)b) || "/-._~%?&=:@,+".Contains((char)b) ? ((char)b).ToString() : $"%{b:X2}"));
}
