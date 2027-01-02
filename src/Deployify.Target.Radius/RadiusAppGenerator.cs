using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Radius;

/// <summary>One manifest resource and the Radius container it became.</summary>
public sealed class GeneratedContainer
{
    /// <summary>The Aspire resource name.</summary>
    public required string Resource { get; init; }

    /// <summary>The Radius container name.</summary>
    public required string Name { get; init; }

    public string? Image { get; init; }
    public int Replicas { get; init; } = 1;

    /// <summary>Binding label to container port.</summary>
    public SortedDictionary<string, int> Ports { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The port the gateway sends traffic to, when the service is public.</summary>
    public int? HttpPort { get; init; }

    public bool IsPublic { get; init; }
    public string? Route { get; init; }
    public string? HealthCheckPath { get; init; }

    /// <summary>The AppHost's probes; <see cref="HealthCheckPath"/> wins over its readiness probe.</summary>
    public IReadOnlyList<HttpProbe> Probes { get; init; } = [];
    public SortedDictionary<string, string> PlainEnv { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Environment variable to the name of the Bicep parameter that holds its value.</summary>
    public SortedDictionary<string, string> SecretEnv { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Display form of the whole environment, secrets masked.</summary>
    public Dictionary<string, string> DisplayEnv { get; init; } = [];

    public List<string> Args { get; init; } = [];
    public List<string> Dependencies { get; init; } = [];

    /// <summary>The Radius secret store that holds this container's secret values.</summary>
    public string SecretStoreName => $"{Name}-secrets";
}

/// <summary>The result of one generation run.</summary>
public sealed class GeneratedApp
{
    public required string ApplicationName { get; init; }
    public required string? Namespace { get; init; }
    public required string BicepExtension { get; init; }
    public required string? GatewayHostname { get; init; }
    public required IReadOnlyList<GeneratedContainer> Containers { get; init; }

    /// <summary>Bicep parameter name to secret value. Never written to the output folder.</summary>
    public required IReadOnlyDictionary<string, string> Secrets { get; init; }

    /// <summary>Things that make the app wrong or undeployable. Validate reports them; plan and apply refuse to go on.</summary>
    public required IReadOnlyList<string> Problems { get; init; }

    /// <summary>Things that deploy but behave differently from the AppHost.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    public required IReadOnlyList<string> Unresolved { get; init; }

    /// <summary>
    /// The containers the gateway routes to, when that isn't <see cref="Containers"/>: a Bicep file
    /// for one container still has to keep the routes of the others, or deploying it removes them.
    /// </summary>
    public IReadOnlyList<GeneratedContainer>? GatewayContainers { get; init; }

    public string FileName => $"{ApplicationName}.bicep";

    /// <summary>
    /// The app with only <paramref name="container"/> in it (and its secret values), for deploying
    /// one container at a time. The gateway keeps the routes of <paramref name="deployed"/>, the
    /// containers that already exist. <c>rad deploy</c> only adds and updates, so the other
    /// containers stay as they are.
    /// </summary>
    public GeneratedApp WithOnly(string container, IEnumerable<string> deployed)
    {
        var only = Containers.Single(c => c.Name == container);
        var routed = deployed.Append(container).ToHashSet(StringComparer.Ordinal);
        var parameters = only.SecretEnv.Values.ToHashSet(StringComparer.Ordinal);
        return new GeneratedApp
        {
            ApplicationName = ApplicationName,
            Namespace = Namespace,
            BicepExtension = BicepExtension,
            GatewayHostname = GatewayHostname,
            Containers = [only],
            GatewayContainers = [.. Containers.Where(c => routed.Contains(c.Name))],
            Secrets = Secrets.Where(s => parameters.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal),
            Problems = Problems,
            Warnings = Warnings,
            Unresolved = Unresolved
        };
    }

    /// <summary>
    /// A Bicep file that puts container <paramref name="name"/> back as <c>rad resource show</c>
    /// printed it: its <paramref name="properties"/> (the container, connections, extensions and
    /// runtimes) in the application. Secret values are references to secret stores, not values.
    /// </summary>
    public string RestoreBicep(string name, System.Text.Json.Nodes.JsonObject properties)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// Written by Deployify to roll a container back. Not kept.");
        sb.AppendLine(BicepExtension);
        sb.AppendLine();
        sb.AppendLine("param environment string");
        sb.AppendLine();
        AppendApplication(sb);
        sb.AppendLine();
        sb.AppendLine($"resource {Bicep.Symbol("c", name)} 'Applications.Core/containers@{Bicep.ApiVersion}' = {{");
        sb.AppendLine($"  name: {Bicep.Str(name)}");
        sb.AppendLine("  properties: {");
        sb.AppendLine("    application: app.id");
        foreach (var key in RestoredProperties.Where(properties.ContainsKey))
        {
            sb.AppendLine($"    {Bicep.Key(key)}: {Bicep.Value(properties[key], "    ")}");
        }

        sb.AppendLine("  }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>The properties of a container a rollback writes back; the rest are Radius's own (status, ids).</summary>
    private static readonly string[] RestoredProperties = ["container", "connections", "extensions", "runtimes", "restartPolicy"];

    private void AppendApplication(StringBuilder sb)
    {
        sb.AppendLine($"resource app 'Applications.Core/applications@{Bicep.ApiVersion}' = {{");
        sb.AppendLine($"  name: {Bicep.Str(ApplicationName)}");
        sb.AppendLine("  properties: {");
        sb.AppendLine("    environment: environment");
        if (Namespace is { Length: > 0 })
        {
            sb.AppendLine("    extensions: [");
            sb.AppendLine($"      {{ kind: 'kubernetesNamespace', namespace: {Bicep.Str(Namespace)} }}");
            sb.AppendLine("    ]");
        }

        sb.AppendLine("  }");
        sb.AppendLine("}");
    }

    public string GatewayName => $"{ApplicationName}-gateway";

    /// <summary>The Bicep file. It holds no secret values: those are parameters, supplied at deploy time.</summary>
    public string ToBicep()
    {
        var sb = new StringBuilder();
        sb.AppendLine("// Generated by Deployify. Do not edit: the next `deployify generate` overwrites this file.");
        sb.AppendLine("// Secret values are not in this file; `deployify apply` passes them as parameters.");
        sb.AppendLine(BicepExtension);
        sb.AppendLine();
        sb.AppendLine("@description('The Radius environment. rad deploy fills this in.')");
        sb.AppendLine("param environment string");
        foreach (var name in Secrets.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.AppendLine();
            sb.AppendLine("@secure()");
            sb.AppendLine($"param {name} string");
        }

        sb.AppendLine();
        AppendApplication(sb);

        foreach (var c in Containers)
        {
            if (c.SecretEnv.Count > 0)
            {
                AppendSecretStore(sb, c);
            }

            AppendContainer(sb, c);
        }

        AppendGateway(sb);
        return sb.ToString();
    }

    /// <summary>The ARM-style parameters file <c>rad deploy --parameters @file</c> reads. Holds secrets: never keep it.</summary>
    public string ToParametersJson()
    {
        var parameters = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var (name, value) in Secrets)
        {
            parameters[name] = new Dictionary<string, string> { ["value"] = value };
        }

        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["$schema"] = "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
            ["contentVersion"] = "1.0.0.0",
            ["parameters"] = parameters
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static void AppendSecretStore(StringBuilder sb, GeneratedContainer c)
    {
        sb.AppendLine();
        sb.AppendLine($"resource {Bicep.Symbol("secrets", c.Name)} 'Applications.Core/secretStores@{Bicep.ApiVersion}' = {{");
        sb.AppendLine($"  name: {Bicep.Str(c.SecretStoreName)}");
        sb.AppendLine("  properties: {");
        sb.AppendLine("    application: app.id");
        sb.AppendLine("    type: 'generic'");
        sb.AppendLine("    data: {");
        foreach (var (key, parameter) in c.SecretEnv)
        {
            sb.AppendLine($"      {Bicep.Key(key)}: {{ value: {parameter} }}");
        }

        sb.AppendLine("    }");
        sb.AppendLine("  }");
        sb.AppendLine("}");
    }

    private static void AppendContainer(StringBuilder sb, GeneratedContainer c)
    {
        sb.AppendLine();
        sb.AppendLine($"resource {Bicep.Symbol("c", c.Name)} 'Applications.Core/containers@{Bicep.ApiVersion}' = {{");
        sb.AppendLine($"  name: {Bicep.Str(c.Name)}");
        sb.AppendLine("  properties: {");
        sb.AppendLine("    application: app.id");
        sb.AppendLine("    container: {");
        sb.AppendLine($"      image: {Bicep.Str(c.Image ?? string.Empty)}");

        if (c.Args.Count > 0)
        {
            sb.AppendLine("      args: [");
            foreach (var arg in c.Args)
            {
                sb.AppendLine($"        {Bicep.Str(arg)}");
            }

            sb.AppendLine("      ]");
        }

        if (c.Ports.Count > 0)
        {
            sb.AppendLine("      ports: {");
            foreach (var (label, port) in c.Ports)
            {
                sb.AppendLine($"        {Bicep.Key(label)}: {{ containerPort: {port}, protocol: 'TCP' }}");
            }

            sb.AppendLine("      }");
        }

        if (c.PlainEnv.Count + c.SecretEnv.Count > 0)
        {
            sb.AppendLine("      env: {");
            foreach (var (key, value) in c.PlainEnv)
            {
                sb.AppendLine($"        {Bicep.Key(key)}: {{ value: {Bicep.Str(value)} }}");
            }

            foreach (var key in c.SecretEnv.Keys)
            {
                sb.AppendLine($"        {Bicep.Key(key)}: {{");
                sb.AppendLine("          valueFrom: {");
                sb.AppendLine($"            secretRef: {{ source: {Bicep.Symbol("secrets", c.Name)}.id, key: {Bicep.Str(key)} }}");
                sb.AppendLine("          }");
                sb.AppendLine("        }");
            }

            sb.AppendLine("      }");
        }

        if (c.HealthCheckPath is { Length: > 0 } path && c.HttpPort is { } httpPort)
        {
            sb.AppendLine("      readinessProbe: {");
            sb.AppendLine("        kind: 'httpGet'");
            sb.AppendLine($"        containerPort: {httpPort}");
            sb.AppendLine($"        path: {Bicep.Str(path)}");
            sb.AppendLine("      }");
        }

        foreach (var probe in c.Probes.Where(p => p.Type != ResourceProbe.Startup))
        {
            AppendProbe(sb, probe, c.Probes);
        }

        sb.AppendLine("    }");
        if (c.Replicas != 1)
        {
            sb.AppendLine("    extensions: [");
            sb.AppendLine($"      {{ kind: 'manualScaling', replicas: {c.Replicas} }}");
            sb.AppendLine("    ]");
        }

        sb.AppendLine("  }");
        sb.AppendLine("}");
    }

    /// <summary>Radius has no startup probe: the time one gives the app is the least the liveness probe waits.</summary>
    private static void AppendProbe(StringBuilder sb, HttpProbe probe, IReadOnlyList<HttpProbe> probes)
    {
        void Add(string name, long? value)
        {
            if (value >= 1)
            {
                sb.AppendLine($"        {name}: {value}");
            }
        }

        sb.AppendLine($"      {probe.Type}Probe: {{");
        sb.AppendLine("        kind: 'httpGet'");
        sb.AppendLine($"        containerPort: {probe.Port}");
        sb.AppendLine($"        path: {Bicep.Str(probe.Path)}");
        Add("initialDelaySeconds", Math.Max(probe.Settings.InitialDelaySeconds ?? 0, probe.Type == ResourceProbe.Liveness ? HttpProbes.StartSeconds(probes) : 0));
        Add("periodSeconds", probe.Settings.PeriodSeconds);
        Add("timeoutSeconds", probe.Settings.TimeoutSeconds);
        Add("failureThreshold", probe.Settings.FailureThreshold);
        sb.AppendLine("      }");
    }

    private void AppendGateway(StringBuilder sb)
    {
        var routes = (GatewayContainers ?? Containers)
            .Where(c => c.IsPublic && c.Route is not null && c.HttpPort is not null)
            // Longest prefix first, so "/" doesn't hide the others when read top to bottom.
            .OrderByDescending(c => c.Route!.Length).ThenBy(c => c.Name, StringComparer.Ordinal)
            .ToList();
        if (routes.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"resource gateway 'Applications.Core/gateways@{Bicep.ApiVersion}' = {{");
        sb.AppendLine($"  name: {Bicep.Str(GatewayName)}");
        sb.AppendLine("  properties: {");
        sb.AppendLine("    application: app.id");
        if (GatewayHostname is { Length: > 0 } host)
        {
            sb.AppendLine($"    hostname: {{ fullyQualifiedHostname: {Bicep.Str(host)} }}");
        }

        sb.AppendLine("    routes: [");
        foreach (var c in routes)
        {
            sb.AppendLine($"      {{ path: {Bicep.Str(c.Route!)}, destination: {Bicep.Str($"http://{c.Name}:{c.HttpPort}")} }}");
        }

        sb.AppendLine("    ]");
        sb.AppendLine("  }");
        sb.AppendLine("}");
    }
}

/// <summary>
/// Builds one Radius application from the Aspire manifest: every project and container becomes an
/// <c>Applications.Core/containers</c> resource, secret values go in a secret store per container,
/// and services with an external HTTP binding are routed by one gateway.
/// </summary>
public sealed class RadiusAppGenerator
{
    private const int BasePort = 8080;

    public async Task<GeneratedApp> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, RadiusTargetConfig cfg, CancellationToken ct = default)
    {
        manifest = manifest.WithInferredReferences();
        var problems = new List<string>();
        var warnings = new List<string>();

        var appName = cfg.EffectiveApplicationName;
        if (!Names.IsValid(appName))
        {
            problems.Add($"Application name '{appName}' isn't valid: use lowercase letters, digits and '-', starting with a letter " +
                         "and not ending with '-', at most 63 characters. Set TargetConfig.radius.ApplicationName.");
        }

        if (cfg.DefaultReplicas < 1)
        {
            problems.Add("TargetConfig.radius.DefaultReplicas must be at least 1.");
        }

        var ports = ServicePorts.Assign(manifest, BasePort);
        var resolver = new ExpressionResolver(manifest, ports, new EndpointStrategy
        {
            Host = Names.Resource,
            // Radius gives every container with a port a Kubernetes Service of its own name.
            Url = (res, _, scheme, port) => scheme is "http" or "https" ? $"http://{Names.Resource(res)}:{port}" : null
        }, ParameterResolution.For(config));

        var workloads = manifest.Resources.Where(kv => kv.Value.IsDeployable).ToList();
        var routes = AssignRoutes(workloads, cfg);
        var containers = new List<GeneratedContainer>();
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var unknown in cfg.UnknownServices(workloads.Select(w => w.Key)))
        {
            warnings.Add($"TargetConfig.radius.Services.{unknown} names no service in the manifest and is ignored.");
        }

        foreach (var (name, resource) in workloads)
        {
            var containerName = Names.Resource(name);
            if (names.TryGetValue(containerName, out var other))
            {
                problems.Add($"{name} and {other} both become container '{containerName}'; rename one of them.");
                continue;
            }

            names[containerName] = name;
            if (containerName != name)
            {
                warnings.Add($"{name} is deployed as container '{containerName}': Radius names are lowercase letters, digits and '-'.");
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            cfg.Services.TryGetValue(name, out var serviceCfg);

            var image = ServiceImage.For(name, resource, config);
            if (image is null)
            {
                problems.Add($"{name}: has no image.");
            }

            var env = await ResolveEnvironmentAsync(resolver, resource.Env, overrides?.Env, ct);
            var secretEnv = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in env.Secrets)
            {
                var parameter = $"secret_{secrets.Count}";
                secrets[parameter] = value.ToString();
                secretEnv[key] = parameter;
            }

            var (httpBinding, httpPort) = HttpPort(name, resource, ports);
            var isPublic = httpBinding is { IsExternal: true };
            var containerPorts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var binding in UsableBindings(resource))
            {
                containerPorts[binding.Key] = ports[(name, binding.Key)];
            }

            var args = new List<string>();
            foreach (var arg in await ResolveArgsAsync(resolver, resource, ct))
            {
                if (arg.IsSecret)
                {
                    problems.Add($"{name}: a container argument holds a secret parameter. Radius passes arguments in the clear; " +
                                 "put the secret in an environment variable instead.");
                }

                args.Add(arg.ToString());
            }

            WarnAboutDifferences(name, resource, warnings);

            containers.Add(new GeneratedContainer
            {
                Resource = name,
                Name = containerName,
                Image = image is null ? null : ImageReference.Format(image, ServiceImage.Tag(name, config)),
                Replicas = overrides?.Count ?? serviceCfg?.Replicas ?? ResourceReplicas.Read(resource) ?? cfg.DefaultReplicas,
                Ports = containerPorts,
                HttpPort = httpPort,
                IsPublic = isPublic,
                Route = isPublic ? routes.GetValueOrDefault(name) : null,
                HealthCheckPath = serviceCfg?.HealthCheckPath,
                Probes = Probes(name, resource, serviceCfg?.HealthCheckPath, label => ports[(name, label)], warnings),
                PlainEnv = new SortedDictionary<string, string>(env.Plain, StringComparer.Ordinal),
                SecretEnv = secretEnv,
                DisplayEnv = ResolvedEnvironment.ForDisplay(env.Plain, env.Secrets),
                Args = args,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? []
            });
        }

        if (containers.Count == 0)
        {
            problems.Add("The manifest has nothing for Radius to run: an application needs at least one project or container.");
        }

        var publicRoutes = containers.Where(c => c.IsPublic && c.Route is not null).ToList();
        foreach (var duplicate in publicRoutes.GroupBy(c => c.Route).Where(g => g.Count() > 1))
        {
            problems.Add($"Route '{duplicate.Key}' is used by {string.Join(" and ", duplicate.Select(c => c.Resource))}; " +
                         "set TargetConfig.radius.Services.<name>.Route.");
        }

        foreach (var container in containers.Where(c => c.HealthCheckPath is { Length: > 0 } && c.HttpPort is null))
        {
            warnings.Add($"{container.Resource}: HealthCheckPath is set but the service has no HTTP binding; no readiness probe is written.");
        }

        return new GeneratedApp
        {
            ApplicationName = appName,
            Namespace = cfg.Namespace,
            BicepExtension = cfg.BicepExtension,
            GatewayHostname = cfg.GatewayHostname,
            Containers = containers,
            Secrets = secrets,
            Problems = problems,
            Warnings = warnings,
            Unresolved = [.. resolver.Unresolved]
        };
    }

    /// <summary>The environment's application with nothing in it, for Bicep files that touch one container.</summary>
    public static GeneratedApp Shell(RadiusTargetConfig cfg) => new()
    {
        ApplicationName = cfg.EffectiveApplicationName,
        Namespace = cfg.Namespace,
        BicepExtension = cfg.BicepExtension,
        GatewayHostname = cfg.GatewayHostname,
        Containers = [],
        Secrets = new Dictionary<string, string>(),
        Problems = [],
        Warnings = [],
        Unresolved = []
    };

    /// <summary>Writes Deployify's bicepconfig.json (which turns on the Radius extension) into <paramref name="directory"/>.</summary>
    public static Task WriteBicepConfigAsync(string directory, CancellationToken ct = default)
        => File.WriteAllTextAsync(Path.Combine(directory, "bicepconfig.json"), BicepConfigJson, new UTF8Encoding(false), ct);

    /// <summary>Writes the Bicep file, and a bicepconfig.json when asked and none is there yet. Returns the paths written.</summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(
        GeneratedApp app, RadiusTargetConfig cfg, string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var written = new List<string>();
        var path = Path.Combine(outputDirectory, app.FileName);
        await File.WriteAllTextAsync(path, app.ToBicep(), new UTF8Encoding(false), ct);
        written.Add(path);

        var configPath = Path.Combine(outputDirectory, "bicepconfig.json");
        if (cfg.WriteBicepConfig && !File.Exists(configPath))
        {
            await File.WriteAllTextAsync(configPath, BicepConfigJson, new UTF8Encoding(false), ct);
            written.Add(configPath);
        }

        return written;
    }

    /// <summary>What <c>rad init</c> writes: the Bicep extension that provides Radius's resource types.</summary>
    internal const string BicepConfigJson = """
        {
          "experimentalFeaturesEnabled": {
            "extensibility": true
          },
          "extensions": {
            "radius": "br:biceptypes.azurecr.io/radius:latest"
          }
        }

        """;

    private static async Task<ResolvedEnvironment> ResolveEnvironmentAsync(
        ExpressionResolver resolver, IReadOnlyDictionary<string, string>? env,
        IReadOnlyDictionary<string, string>? overrides, CancellationToken ct)
    {
        var result = new ResolvedEnvironment();
        foreach (var (key, value) in env ?? new Dictionary<string, string>())
        {
            result.Set(key, await resolver.ResolveAsync(value, ct));
        }

        foreach (var (key, value) in overrides ?? new Dictionary<string, string>())
        {
            result.SetPlain(key, value);
        }

        return result;
    }

    private static async Task<List<ResolvedValue>> ResolveArgsAsync(
        ExpressionResolver resolver, AspireResource resource, CancellationToken ct)
    {
        var result = new List<ResolvedValue>();
        if (resource.ExtensionData is { } ext &&
            ext.TryGetValue("args", out var args) &&
            args.ValueKind == JsonValueKind.Array)
        {
            foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String))
            {
                result.Add(await resolver.ResolveAsync(arg.GetString()!, ct));
            }
        }

        return result;
    }

    /// <summary>A project's https binding is left out when it has an http one: nothing listens on it (no certificate).</summary>
    private static List<KeyValuePair<string, AspireBinding>> UsableBindings(AspireResource resource)
    {
        var bindings = resource.Bindings ?? [];
        var hasHttp = bindings.Any(b => b.Value.Scheme == "http");
        return [.. bindings.Where(b => !(resource.IsProject && hasHttp && b.Value.Scheme == "https"))];
    }

    /// <summary>
    /// The AppHost's probes, without those Radius can't call. The environment's <paramref name="path"/> replaces the
    /// readiness probe; empty, it turns every probe off.
    /// </summary>
    private static List<HttpProbe> Probes(string name, AspireResource resource, string? path, Func<string, int> port, List<string> warnings)
    {
        if (path == "")
        {
            return [];
        }

        var all = HttpProbe.Read(name, resource, port);
        foreach (var probe in all.Where(p => p.Https))
        {
            warnings.Add($"{name}: its {probe} is left out: Radius only probes over HTTP, without TLS.");
        }

        return [.. all.Where(p => !p.Https && (path is null || p.Type != ResourceProbe.Readiness))];
    }

    /// <summary>The binding that carries HTTP (external ones first, http before https) and its container port.</summary>
    private static (AspireBinding? Http, int? HttpPort) HttpPort(
        string name, AspireResource resource, IReadOnlyDictionary<(string, string), int> ports)
    {
        var http = UsableBindings(resource)
            .Where(b => b.Value.IsHttp)
            .OrderByDescending(b => b.Value.IsExternal)
            .ThenBy(b => b.Value.Scheme == "http" ? 0 : 1)
            .Select(b => (KeyValuePair<string, AspireBinding>?)b)
            .FirstOrDefault();

        int? httpPort = http is { } h ? ports[(name, h.Key)] : null;
        return (http?.Value, httpPort);
    }

    /// <summary>
    /// Public path prefixes: configured routes first, then "/" for the first external service
    /// that has none (when nothing claimed "/"), then "/{name}" for the rest.
    /// </summary>
    private static Dictionary<string, string> AssignRoutes(
        IEnumerable<KeyValuePair<string, AspireResource>> workloads, RadiusTargetConfig cfg)
    {
        var external = workloads
            .Where(kv => kv.Value.Bindings?.Values.Any(b => b.IsHttp && b.IsExternal) == true)
            .Select(kv => kv.Key)
            .ToList();

        var routes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in external)
        {
            if (cfg.Services.TryGetValue(name, out var s) && s.Route is { Length: > 0 } route)
            {
                routes[name] = route.StartsWith('/') ? route : "/" + route;
            }
        }

        var rootTaken = routes.ContainsValue("/");
        foreach (var name in external.Where(n => !routes.ContainsKey(n)))
        {
            routes[name] = rootTaken ? "/" + Names.Resource(name) : "/";
            rootTaken = true;
        }

        return routes;
    }

    private static void WarnAboutDifferences(string name, AspireResource resource, List<string> warnings)
    {
        if (resource.ExtensionData is { } ext)
        {
            foreach (var key in new[] { "volumes", "bindMounts" })
            {
                if (ext.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0)
                {
                    warnings.Add($"{name}: its {key} aren't deployed; anything it writes to them is lost when the pod restarts. " +
                                 "Radius volumes and recipe-backed databases aren't supported by this plugin yet.");
                }
            }
        }

        if (resource.HasDaprSidecar)
        {
            warnings.Add($"{name}: this plugin doesn't add Radius's Dapr extension; it is deployed without a sidecar.");
        }
    }
}
