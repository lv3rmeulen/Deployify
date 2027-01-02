using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Render;

/// <summary>A persistent disk on a service.</summary>
public sealed record DesiredDisk(string Name, string MountPath, int SizeGB);

/// <summary>One manifest resource and the Render service it becomes.</summary>
public sealed class DesiredService
{
    public required string Resource { get; init; }

    /// <summary>The service's name on Render.</summary>
    public required string Name { get; init; }

    public required RenderServiceType Type { get; init; }

    /// <summary>The image Render pulls, with its tag or digest.</summary>
    public required string ImagePath { get; init; }

    public required string Plan { get; init; }

    public required int Instances { get; init; }

    public string? HealthCheckPath { get; init; }

    public bool RenderSubdomain { get; init; } = true;

    public string? PreDeployCommand { get; init; }

    public DesiredDisk? Disk { get; init; }

    public IReadOnlyList<string> CustomDomains { get; init; } = [];

    /// <summary>Every environment variable, secrets included, as Render gets them.</summary>
    public required IReadOnlyDictionary<string, string> Env { get; init; }

    /// <summary>The keys of <see cref="Env"/> whose values hold a secret.</summary>
    public required IReadOnlySet<string> SecretKeys { get; init; }

    /// <summary><see cref="Env"/> with secrets masked.</summary>
    public required IReadOnlyDictionary<string, string> DisplayEnv { get; init; }

    public int? HttpPort { get; init; }

    public IReadOnlyList<int> Ports { get; init; } = [];

    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>The API's name for <see cref="Type"/>.</summary>
    public string ApiType => ApiTypeOf(Type);

    public static string ApiTypeOf(RenderServiceType type) => type switch
    {
        RenderServiceType.Web => "web_service",
        RenderServiceType.Private => "private_service",
        _ => "background_worker"
    };

    /// <summary>The POST /services body.</summary>
    public JsonObject CreateBody(string ownerId, string? environmentId, string region, string? registryCredentialId)
    {
        var body = new JsonObject
        {
            ["type"] = ApiType,
            ["name"] = Name,
            ["ownerId"] = ownerId,
            ["image"] = Image(ownerId, registryCredentialId),
            ["envVars"] = RenderApi.EnvArray(Env)
        };
        if (environmentId is not null)
        {
            body["environmentId"] = environmentId;
        }

        var details = Details();
        details["region"] = region;
        details["numInstances"] = Instances;
        if (Disk is { } disk)
        {
            details["disk"] = new JsonObject { ["name"] = disk.Name, ["mountPath"] = disk.MountPath, ["sizeGB"] = disk.SizeGB };
        }

        body["serviceDetails"] = details;
        return body;
    }

    /// <summary>
    /// The PATCH /services/{id} body. The image is left out unless the credential changes:
    /// the deploy Deployify starts next names the image, and a changed image here would start
    /// a deploy of its own.
    /// </summary>
    public JsonObject UpdateBody(string ownerId, string? registryCredentialId, bool includeImage, bool clearHealthCheck = false)
    {
        var details = Details();
        if (clearHealthCheck && Type == RenderServiceType.Web && HealthCheckPath is null)
        {
            details["healthCheckPath"] = "";
        }

        var body = new JsonObject { ["serviceDetails"] = details };
        if (includeImage)
        {
            body["image"] = Image(ownerId, registryCredentialId);
        }

        return body;
    }

    private JsonObject Image(string ownerId, string? registryCredentialId)
    {
        var image = new JsonObject { ["ownerId"] = ownerId, ["imagePath"] = ImagePath };
        if (registryCredentialId is not null)
        {
            image["registryCredentialId"] = registryCredentialId;
        }

        return image;
    }

    private JsonObject Details()
    {
        var details = new JsonObject { ["runtime"] = "image", ["plan"] = Plan };
        if (Type == RenderServiceType.Web)
        {
            if (HealthCheckPath is not null)
            {
                details["healthCheckPath"] = HealthCheckPath;
            }

            details["renderSubdomainPolicy"] = RenderSubdomain ? "enabled" : "disabled";
        }

        if (PreDeployCommand is not null)
        {
            details["preDeployCommand"] = PreDeployCommand;
        }

        return details;
    }
}

/// <summary>The result of one generation run.</summary>
public sealed class GeneratedRender
{
    public required string Project { get; init; }
    public required string Environment { get; init; }
    public required string Region { get; init; }
    public required string Prefix { get; init; }

    public required IReadOnlyList<DesiredService> Services { get; init; }

    public required IReadOnlyList<RenderDatabase> Databases { get; init; }

    /// <summary>Things that make the deployment wrong or impossible. Validate reports them; plan and apply refuse to go on.</summary>
    public required IReadOnlyList<string> Problems { get; init; }

    /// <summary>Things that deploy but behave differently from the AppHost.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    public required IReadOnlyList<string> Unresolved { get; init; }

    public string FileName => $"{Prefix.TrimEnd('-')}.render.json";

    /// <summary>Indented, and without escaping the placeholders' angle brackets: the file is for people to read.</summary>
    public static JsonSerializerOptions FileJsonOptions { get; } = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Resource names, services and databases, by Render name.</summary>
    public IReadOnlyDictionary<string, string> ResourceByName
        => Services.Select(s => (s.Name, s.Resource)).Concat(Databases.Select(d => (d.Name, d.Resource)))
            .ToDictionary(x => x.Name, x => x.Resource, StringComparer.Ordinal);

    /// <summary>What will be deployed, secrets masked, for the file Deployify writes.</summary>
    public JsonObject ToDisplayJson() => new()
    {
        ["project"] = Project,
        ["environment"] = Environment,
        ["region"] = Region,
        ["services"] = new JsonArray([.. Services.Select(s =>
        {
            var node = new JsonObject
            {
                ["name"] = s.Name,
                ["resource"] = s.Resource,
                ["type"] = s.ApiType,
                ["image"] = s.ImagePath,
                ["plan"] = s.Plan,
                ["numInstances"] = s.Instances
            };
            if (s.HealthCheckPath is not null)
            {
                node["healthCheckPath"] = s.HealthCheckPath;
            }

            if (s.PreDeployCommand is not null)
            {
                node["preDeployCommand"] = s.PreDeployCommand;
            }

            if (s.Disk is { } disk)
            {
                node["disk"] = new JsonObject { ["name"] = disk.Name, ["mountPath"] = disk.MountPath, ["sizeGB"] = disk.SizeGB };
            }

            if (s.CustomDomains.Count > 0)
            {
                node["customDomains"] = new JsonArray([.. s.CustomDomains.Select(d => (JsonNode)JsonValue.Create(d))]);
            }

            node["envVars"] = new JsonObject([.. s.DisplayEnv.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => KeyValuePair.Create(e.Key, (JsonNode?)JsonValue.Create(e.Value)))]);
            return (JsonNode)node;
        })]),
        ["databases"] = new JsonArray([.. Databases.Select(d =>
        {
            var node = new JsonObject
            {
                ["name"] = d.Name,
                ["resource"] = d.Resource,
                ["kind"] = d.IsPostgres ? "postgres" : "keyValue",
                ["plan"] = d.Plan
            };
            if (d.Version is not null)
            {
                node["version"] = d.Version;
            }

            if (d.DatabaseName is not null)
            {
                node["databaseName"] = d.DatabaseName;
            }

            return (JsonNode)node;
        })])
    };
}

/// <summary>What generation knows about the live environment: hostnames and database connections.</summary>
public sealed class RenderKnownState
{
    public static readonly RenderKnownState None = new();

    /// <summary>Each existing service's hostname on the private network (its slug), by resource name.</summary>
    public IReadOnlyDictionary<string, string> Hosts { get; init; } = new Dictionary<string, string>();

    /// <summary>Each existing database's connection, by resource name.</summary>
    public IReadOnlyDictionary<string, RenderDbConnection> Connections { get; init; } = new Dictionary<string, RenderDbConnection>();
}

/// <summary>Builds the Render services and databases for an Aspire manifest.</summary>
public sealed class RenderGenerator
{
    private const int BasePort = 8080;

    public async Task<GeneratedRender> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, RenderTargetConfig cfg, RenderKnownState? known = null,
        Func<string, string?>? getVariable = null, CancellationToken ct = default)
    {
        known ??= RenderKnownState.None;
        manifest = manifest.WithInferredReferences();
        var problems = new List<string>();
        var warnings = new List<string>();

        if (!RenderTargetConfig.Regions.Contains(cfg.Region))
        {
            problems.Add($"Region '{cfg.Region}' isn't a Render region: use {string.Join(", ", RenderTargetConfig.Regions)}.");
        }

        var databases = RenderDatabases.Find(manifest, cfg, problems)
            .Select(d => known.Connections.TryGetValue(d.Resource, out var c) ? d with { Connection = c } : d)
            .ToList();
        var managed = databases.Select(d => d.Resource).ToHashSet(StringComparer.Ordinal);

        var ports = ServicePorts.Assign(manifest, BasePort);
        string Host(string resource) => known.Hosts.GetValueOrDefault(resource) ?? cfg.NameOf(resource);
        var resolver = new ExpressionResolver(manifest, ports, new EndpointStrategy
        {
            Host = Host,
            // Services reach each other on Render's private network at http://<slug>:<port>.
            Url = (res, _, scheme, port) => scheme is "http" or "https" ? $"http://{Host(res)}:{port}" : null
        }, ParameterResolution.For(config), RenderDatabases.Handlers(databases));

        var workloads = manifest.Resources
            .Where(kv => kv.Value.IsDeployable && !managed.Contains(kv.Key))
            .ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var db in databases)
        {
            names[db.Name] = db.Resource;
        }

        var referenced = workloads
            .SelectMany(kv => kv.Value.References?.Select(r => r.Name) ?? [])
            .ToHashSet(StringComparer.Ordinal);

        var services = new List<DesiredService>();
        foreach (var (name, resource) in workloads)
        {
            var renderName = cfg.NameOf(name);
            if (names.TryGetValue(renderName, out var other))
            {
                problems.Add($"{name} and {other} both become '{renderName}' on Render; rename one of them.");
                continue;
            }

            names[renderName] = name;
            config.ServiceOverrides.TryGetValue(name, out var overrides);
            cfg.Services.TryGetValue(name, out var serviceCfg);

            var image = ServiceImage.For(name, resource, config);
            if (image is null)
            {
                problems.Add($"{name}: has no image.");
            }

            // Environment
            var env = new ResolvedEnvironment();
            foreach (var (key, value) in resource.Env ?? new Dictionary<string, string>())
            {
                env.Set(key, await resolver.ResolveAsync(value, ct));
            }

            var overridden = overrides?.Env.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
            RenderDatabases.RewriteConnectionProperties(env, databases, overridden);
            foreach (var (key, value) in overrides?.Env ?? new Dictionary<string, string>())
            {
                env.SetPlain(key, value);
            }

            // Ports and type
            var (httpBinding, httpPort, otherPorts) = Ports(name, resource, ports);
            var type = serviceCfg?.Type
                       ?? (httpBinding is { IsExternal: true } ? RenderServiceType.Web
                           : otherPorts.Count > 0 || httpPort is not null ? RenderServiceType.Private
                           : RenderServiceType.Worker);

            if (type == RenderServiceType.Web)
            {
                if (httpPort is null)
                {
                    problems.Add($"{name}: a web service needs an HTTP endpoint; set Services.{name}.Type to \"Private\" or \"Worker\".");
                }
                else if (!env.Plain.ContainsKey("PORT") && !env.Secrets.ContainsKey("PORT"))
                {
                    // Render sends public traffic to the port in PORT.
                    env.SetPlain("PORT", httpPort.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            var plan = serviceCfg?.Plan ?? cfg.DefaultPlan;
            var instances = overrides?.Count ?? serviceCfg?.Instances ?? ResourceReplicas.Read(resource) ?? cfg.DefaultInstances;
            if (instances < 1)
            {
                problems.Add($"{name}: needs at least one instance; Render can't scale an image service to zero.");
            }

            if (plan == "free" && type != RenderServiceType.Web)
            {
                problems.Add($"{name}: Render's free plan is for web services only; set Services.{name}.Plan or DefaultPlan to a paid plan such as \"starter\".");
            }
            else if (plan == "free" && referenced.Contains(name))
            {
                warnings.Add($"{name}: free web services can't receive private traffic, so the services that use it can't reach it. Use a paid plan.");
            }

            var disk = Disk(name, resource, serviceCfg, warnings);
            if (disk is not null && instances > 1)
            {
                problems.Add($"{name}: a service with a disk runs one instance on Render, not {instances}.");
            }

            if (disk is not null && plan == "free")
            {
                problems.Add($"{name}: free services can't have a disk; use a paid plan.");
            }

            var domains = serviceCfg?.CustomDomains ?? [];
            if (domains.Count > 0 && type != RenderServiceType.Web)
            {
                problems.Add($"{name}: only web services have custom domains.");
            }

            if (serviceCfg?.HealthCheckPath is { Length: > 0 } && type != RenderServiceType.Web)
            {
                warnings.Add($"{name}: Render only checks the health of web services, so HealthCheckPath is ignored.");
            }

            // The environment's path wins, and "" turns the check off.
            var healthCheckPath = type != RenderServiceType.Web || serviceCfg?.HealthCheckPath == "" ? null
                : serviceCfg?.HealthCheckPath;
            if (serviceCfg?.HealthCheckPath is null)
            {
                healthCheckPath = HttpProbes.One(name, HttpProbe.Read(name, resource, label => ports[(name, label)]), "Render", restarts: true,
                    p => type == RenderServiceType.Web && p.Port == httpPort && !p.Https, "the HTTP port of a web service", warnings.Add)?.Path;
            }

            WarnAboutDifferences(name, resource, warnings);

            var all = new SortedDictionary<string, string>(env.Plain, StringComparer.Ordinal);
            foreach (var (key, value) in env.Secrets)
            {
                all[key] = value.ToString();
            }

            foreach (var key in all.Keys.Where(k => !EnvKey.IsValid(k)))
            {
                problems.Add($"{name}: environment variable '{key}' isn't a valid name (letters, digits and '_', not starting with a digit).");
            }

            services.Add(new DesiredService
            {
                Resource = name,
                Name = renderName,
                Type = type,
                ImagePath = image is null ? "" : RenderNames.ImagePath(image, ServiceImage.Tag(name, config)),
                Plan = plan,
                Instances = disk is null ? Math.Max(instances, 1) : 1,
                HealthCheckPath = healthCheckPath,
                RenderSubdomain = serviceCfg?.RenderSubdomain ?? true,
                PreDeployCommand = serviceCfg?.PreDeployCommand,
                Disk = disk,
                CustomDomains = type == RenderServiceType.Web ? domains : [],
                Env = all,
                SecretKeys = env.Secrets.Keys.ToHashSet(StringComparer.Ordinal),
                DisplayEnv = ResolvedEnvironment.ForDisplay(env.Plain, env.Secrets),
                HttpPort = httpPort,
                Ports = [.. new[] { httpPort }.OfType<int>().Concat(otherPorts).Distinct()],
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? []
            });
        }

        foreach (var adopt in cfg.Adopt.Where(a => !manifest.Resources.ContainsKey(a)))
        {
            warnings.Add($"Adopt lists '{adopt}', which isn't a resource in the AppHost.");
        }

        if (services.Count == 0)
        {
            problems.Add("The manifest has nothing for Render to run: no project or container to deploy as a service.");
        }

        return new GeneratedRender
        {
            Project = cfg.Project,
            Environment = cfg.EffectiveEnvironment,
            Region = cfg.Region,
            Prefix = cfg.EffectivePrefix,
            Services = services,
            Databases = databases,
            Problems = problems,
            Warnings = warnings,
            Unresolved = [.. resolver.Unresolved]
        };
    }

    /// <summary>Writes what will be deployed, secrets masked, so the file is safe to keep and review.</summary>
    public static async Task<string> WriteAsync(GeneratedRender render, string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, render.FileName);
        var json = render.ToDisplayJson().ToJsonString(GeneratedRender.FileJsonOptions);
        await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false), ct);
        return path;
    }

    /// <summary>
    /// The binding that serves HTTP and the ports everything else listens on. A project's https
    /// binding is left out when it has an http one: nothing listens on it (no certificate).
    /// </summary>
    private static (AspireBinding? Http, int? HttpPort, List<int> Others) Ports(
        string name, AspireResource resource, IReadOnlyDictionary<(string, string), int> ports)
    {
        var bindings = resource.Bindings ?? [];
        var hasHttp = bindings.Any(b => b.Value.Scheme == "http");
        var usable = bindings
            .Where(b => !(resource.IsProject && hasHttp && b.Value.Scheme == "https"))
            .ToList();

        var http = usable
            .Where(b => b.Value.IsHttp)
            .OrderByDescending(b => b.Value.IsExternal)
            .ThenBy(b => b.Value.Scheme == "http" ? 0 : 1)
            .Select(b => (KeyValuePair<string, AspireBinding>?)b)
            .FirstOrDefault();

        int? httpPort = http is { } h ? ports[(name, h.Key)] : null;
        var others = usable
            .Where(b => http is null || b.Key != http.Value.Key)
            .Select(b => ports[(name, b.Key)])
            .Where(p => p != httpPort)
            .Distinct()
            .Order()
            .ToList();

        return (http?.Value, httpPort, others);
    }

    /// <summary>
    /// The disk of a resource with a volume in the AppHost. Render attaches one disk per
    /// service, so further volumes and bind mounts are dropped with a warning.
    /// </summary>
    private static DesiredDisk? Disk(string name, AspireResource resource, RenderServiceConfig? serviceCfg, List<string> warnings)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return null;
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == JsonValueKind.Array && binds.GetArrayLength() > 0)
        {
            warnings.Add($"{name}: Render can't mount files from your machine, so its bind mounts are dropped.");
        }

        if (!ext.TryGetValue("volumes", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            return null;
        }

        var volumes = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object).ToList();
        if (volumes.Count > 1)
        {
            warnings.Add($"{name}: Render attaches one disk per service; only the first of its {volumes.Count} volumes is kept.");
        }

        var target = serviceCfg?.DiskMountPath is { Length: > 0 } configured
            ? configured
            : volumes[0].TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(target))
        {
            warnings.Add($"{name}: its volume has no target path, so no disk is attached. Set Services.{name}.DiskMountPath.");
            return null;
        }

        return new DesiredDisk("data", target, Math.Max(serviceCfg?.DiskSizeGB ?? 1, 1));
    }

    private static void WarnAboutDifferences(string name, AspireResource resource, List<string> warnings)
    {
        if (resource.ExtensionData is { } ext &&
            ext.TryGetValue("args", out var args) && args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0)
        {
            warnings.Add($"{name}: its container args aren't passed on; Render runs the image's own command. " +
                         "Bake the arguments into the image to keep them.");
        }

        if (resource.HasDaprSidecar)
        {
            warnings.Add($"{name}: Render has no Dapr sidecars; it is deployed without one.");
        }
    }
}

internal static partial class EnvKey
{
    public static bool IsValid(string key) => Pattern().IsMatch(key);

    [System.Text.RegularExpressions.GeneratedRegex("^[_A-Za-z][_A-Za-z0-9]*$")]
    private static partial System.Text.RegularExpressions.Regex Pattern();
}
