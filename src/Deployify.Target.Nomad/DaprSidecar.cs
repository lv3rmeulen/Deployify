using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Deployify.Core.Models;
using Deployify.Target.Nomad.Api;

namespace Deployify.Target.Nomad;

/// <summary>The ports of one Dapr sidecar: its HTTP and gRPC APIs and its metrics.</summary>
public sealed record DaprSidecarPorts(int Http, int Grpc, int Metrics);

/// <summary>
/// The files a Dapr sidecar reads, and where: component and configuration files shipped in the
/// job as templates (from a folder next to deployify-state.json), or bind-mounted from the node.
/// </summary>
/// <param name="Templates">The files shipped with the job, written into the sidecar's <c>local/</c> folder.</param>
/// <param name="NodePaths">Paths on the node to mount, read-only, at the same path in the sidecar.</param>
/// <param name="ResourcesPath">The <c>--resources-path</c> daprd reads components from, or null.</param>
/// <param name="ConfigPath">The <c>--config</c> daprd reads, or null.</param>
public sealed record DaprFiles(
    IReadOnlyList<NomadTemplate> Templates, IReadOnlyList<string> NodePaths, string? ResourcesPath, string? ConfigPath)
{
    public static readonly DaprFiles None = new([], [], null, null);
}

/// <summary>The Dapr sidecar task that runs next to a service's own task (Nomad and Nomad + Consul).</summary>
public static class DaprSidecar
{
    /// <summary>The metrics port the first sidecar without one of its own gets; daprd's default.</summary>
    public const int BaseMetricsPort = 9090;

    /// <summary>Where shipped component files land, inside the sidecar.</summary>
    public const string ComponentsFolder = "/local/dapr/components";

    /// <summary>Where a shipped configuration file lands, inside the sidecar.</summary>
    public const string ConfigFile = "/local/dapr/config.yaml";

    // Delimiters no Dapr file uses, so the files are copied as they are, "{{" included.
    private const string LeftDelim = "[[deployify-template-off";
    private const string RightDelim = "deployify-template-off]]";

    /// <summary>
    /// Ports for every Dapr sidecar in the manifest. The ports the AppHost gives a sidecar are kept;
    /// the others are handed out from <see cref="DaprConfig.DaprHttpPort"/>,
    /// <see cref="DaprConfig.DaprGrpcPort"/> and <see cref="BaseMetricsPort"/> upwards, skipping
    /// every port already taken, so no two sidecars, and no sidecar and app, want the same one.
    /// </summary>
    public static IReadOnlyDictionary<string, DaprSidecarPorts> AssignPorts(
        AspireManifest manifest, DaprConfig dapr, IEnumerable<int> appPorts)
    {
        var sidecars = manifest.Resources.Where(r => r.Value.IsDeployable && r.Value.HasDaprSidecar).ToList();
        var used = new HashSet<int>(appPorts);
        foreach (var (_, resource) in sidecars)
        {
            if (Annotation(resource, DaprConstants.HttpPortAnnotation) is { } h)
            {
                used.Add(h);
            }

            if (Annotation(resource, DaprConstants.GrpcPortAnnotation) is { } g)
            {
                used.Add(g);
            }
        }

        var nextHttp = dapr.DaprHttpPort;
        var nextGrpc = dapr.DaprGrpcPort;
        var nextMetrics = BaseMetricsPort;
        var result = new Dictionary<string, DaprSidecarPorts>(StringComparer.Ordinal);
        foreach (var (name, resource) in sidecars)
        {
            var http = Annotation(resource, DaprConstants.HttpPortAnnotation) ?? Next(ref nextHttp);
            var grpc = Annotation(resource, DaprConstants.GrpcPortAnnotation) ?? Next(ref nextGrpc);
            result[name] = new DaprSidecarPorts(http, grpc, Next(ref nextMetrics));
        }

        return result;

        int Next(ref int next)
        {
            while (used.Contains(next))
            {
                next++;
            }

            used.Add(next);
            return next++;
        }
    }

    /// <summary>
    /// The component and configuration files of <paramref name="dapr"/>. A path that starts with
    /// <c>/</c> is a path on the Nomad nodes, mounted into the sidecar. Any other path names a folder
    /// (or, for the configuration, a file) next to deployify-state.json, in
    /// <paramref name="stateDirectory"/>, whose <c>.yaml</c> files are shipped with the job.
    /// </summary>
    public static DaprFiles Files(DaprConfig dapr, string? stateDirectory)
    {
        if (dapr.ComponentsPath is null && dapr.ConfigPath is null)
        {
            return DaprFiles.None;
        }

        var templates = new List<NomadTemplate>();
        var nodePaths = new List<string>();
        string? resources = null, config = null;

        if (dapr.ComponentsPath is { } components)
        {
            if (IsNodePath(components))
            {
                nodePaths.Add(components);
                resources = components;
            }
            else
            {
                var folder = Local(components, stateDirectory);
                if (!Directory.Exists(folder))
                {
                    throw new InvalidOperationException(
                        $"The Dapr components folder '{components}' ({folder}) doesn't exist. Give a folder next to " +
                        "deployify-state.json to ship its files with each job, or a path on the Nomad nodes that starts with '/'.");
                }

                foreach (var file in Directory.GetFiles(folder)
                             .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
                                         f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                             .Order(StringComparer.Ordinal))
                {
                    templates.Add(Copy(File.ReadAllText(file), $"local/dapr/components/{Path.GetFileName(file)}"));
                }

                resources = ComponentsFolder;
            }
        }

        if (dapr.ConfigPath is { } configPath)
        {
            if (IsNodePath(configPath))
            {
                nodePaths.Add(configPath);
                config = configPath;
            }
            else
            {
                var file = Local(configPath, stateDirectory);
                if (!File.Exists(file))
                {
                    throw new InvalidOperationException(
                        $"The Dapr configuration file '{configPath}' ({file}) doesn't exist. Give a file next to " +
                        "deployify-state.json to ship it with each job, or a path on the Nomad nodes that starts with '/'.");
                }

                templates.Add(Copy(File.ReadAllText(file), "local/dapr/config.yaml"));
                config = ConfigFile;
            }
        }

        return new DaprFiles(templates, nodePaths, resources, config);
    }

    /// <summary>
    /// A prestart sidecar task running daprd. With <paramref name="hostNetwork"/> it shares the
    /// host's network; otherwise it shares the group's network namespace and reaches the app on localhost.
    /// </summary>
    public static NomadTask Task(
        string jobName, string? appId, DaprEndpoint app, DaprSidecarPorts ports, string version,
        DaprConfig dapr, DaprFiles files, string driver, bool hostNetwork, NomadResources? resources = null)
    {
        var args = new List<string>
        {
            "./daprd",
            "--app-id", appId ?? jobName,
            "--dapr-http-port", ports.Http.ToString(CultureInfo.InvariantCulture),
            "--dapr-grpc-port", ports.Grpc.ToString(CultureInfo.InvariantCulture),
            "--metrics-port", ports.Metrics.ToString(CultureInfo.InvariantCulture),
            "--log-level", dapr.LogLevel
        };
        if (app.Port is { } appPort)
        {
            args.AddRange(["--app-port", appPort.ToString(CultureInfo.InvariantCulture)]);
        }

        if (app.Protocol is { } protocol)
        {
            args.AddRange(["--app-protocol", protocol]);
        }

        if (files.ResourcesPath is not null)
        {
            args.AddRange(["--resources-path", files.ResourcesPath]);
        }

        if (files.ConfigPath is not null)
        {
            args.AddRange(["--config", files.ConfigPath]);
        }

        var config = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["image"] = $"{DaprConstants.SidecarImage}:{version}"
        };
        if (hostNetwork)
        {
            config["network_mode"] = "host";
        }

        config["args"] = args;
        if (files.NodePaths.Count > 0)
        {
            // Docker needs the plugin's volumes.enabled on the clients to bind a node path.
            if (driver == "podman")
            {
                config["volumes"] = files.NodePaths.Select(p => $"{p}:{p}:ro").ToList();
            }
            else
            {
                config["mount"] = files.NodePaths
                    .Select(p => new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["type"] = "bind", ["source"] = p, ["target"] = p, ["readonly"] = true
                    })
                    .ToList();
            }
        }

        return new NomadTask
        {
            Name = $"{jobName}-dapr",
            Driver = driver,
            Config = config,
            Templates = files.Templates.Count > 0 ? [.. files.Templates] : null,
            Resources = resources ?? new NomadResources { Cpu = NomadServiceSettings.DefaultDaprCpu, MemoryMB = NomadServiceSettings.DefaultDaprMemory },
            Lifecycle = new NomadTaskLifecycle { Hook = "prestart", Sidecar = true }
        };
    }

    /// <summary>The env vars that tell the Dapr SDK in the app where its sidecar listens.</summary>
    public static IEnumerable<KeyValuePair<string, string>> AppEnv(DaprSidecarPorts ports)
    {
        yield return new("DAPR_HTTP_PORT", ports.Http.ToString(CultureInfo.InvariantCulture));
        yield return new("DAPR_GRPC_PORT", ports.Grpc.ToString(CultureInfo.InvariantCulture));
    }

    private static bool IsNodePath(string path) => path.StartsWith('/');

    private static string Local(string path, string? stateDirectory)
        => Path.GetFullPath(Path.Combine(stateDirectory ?? Directory.GetCurrentDirectory(), path));

    // Line endings are made LF, so a checkout on Windows ships the same job as one on Linux
    // and deploying from either doesn't roll the jobs out again.
    private static NomadTemplate Copy(string content, string destination) => new()
    {
        EmbeddedTmpl = content.Replace("\r\n", "\n", StringComparison.Ordinal),
        DestPath = destination,
        ChangeMode = "restart",
        LeftDelim = LeftDelim,
        RightDelim = RightDelim
    };

    private static int? Annotation(AspireResource resource, string key)
        => resource.Annotations is { } a && a.TryGetValue(key, out var v) &&
           int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            ? port
            : null;
}
