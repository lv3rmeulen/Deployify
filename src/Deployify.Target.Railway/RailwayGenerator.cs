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

namespace Deployify.Target.Railway;

/// <summary>
/// One manifest resource as the Railway resource it becomes, in the shape Railway's change sets
/// use: <c>{ address, type, name, source, deploy, variables }</c> for a service, and
/// <c>{ address, type, engine, name, image, output, source }</c> for a database.
/// </summary>
public sealed class RailwayResource
{
    /// <summary>The Aspire resource name, which is also the Railway service name.</summary>
    public required string Name { get; init; }

    /// <summary><c>service</c>, <c>database</c>, <c>volume</c> or <c>bucket</c>.</summary>
    public required string Type { get; init; }

    /// <summary>True for what holds data (databases, volumes, buckets): never deleted without <c>--volumes</c>.</summary>
    public bool IsData => Type is "database" or "volume" or "bucket";

    /// <summary>The address Railway's change sets and IaC ownership use: <c>service.api</c>.</summary>
    public string Address => $"{Type}.{Name}";

    /// <summary>The resource with real values, to send to Railway.</summary>
    public required JsonObject Node { get; init; }

    /// <summary>The variables that hold a secret; their values are masked in files and output.</summary>
    public IReadOnlySet<string> SecretVariables { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>The port Railway's generated public domain routes to, or null for no public domain.</summary>
    public int? PublicPort { get; init; }

    /// <summary>Custom domains routed to <see cref="PublicPort"/>.</summary>
    public IReadOnlyList<string> CustomDomains { get; init; } = [];

    /// <summary>The volume mounted into this service, by name, or null.</summary>
    public string? VolumeName { get; init; }

    /// <summary>The buckets whose credentials this service gets, with the variable prefix of each.</summary>
    public IReadOnlyList<(string Bucket, string Prefix)> Buckets { get; init; } = [];

    public string? Image { get; init; }

    public int Replicas { get; init; } = 1;

    public string? Region { get; init; }

    public List<string> Ports { get; init; } = [];

    public Dictionary<string, string> DisplayEnv { get; init; } = [];

    public List<string> Dependencies { get; init; } = [];

    /// <summary>What the resource is, for explain: "service, public", "service, private", "worker", "Postgres database".</summary>
    public required string Description { get; init; }

    /// <summary>The variables the resource declares, by name; empty for a database.</summary>
    public JsonObject Variables => Node["variables"] as JsonObject ?? [];

    /// <summary>Adds a secret variable, such as a bucket credential Deployify reads from Railway.</summary>
    public void SetSecret(string key, string value)
    {
        if (Node["variables"] is not JsonObject variables)
        {
            Node["variables"] = variables = [];
        }

        variables[key] = new JsonObject { ["type"] = "literal", ["value"] = value };
        ((HashSet<string>)SecretVariables).Add(key);
        DisplayEnv[key] = "****";
    }

    /// <summary>The node with secret variable values masked, for files and output.</summary>
    public JsonObject DisplayNode()
    {
        var copy = Node.DeepClone().AsObject();
        if (copy["variables"] is JsonObject variables)
        {
            foreach (var key in SecretVariables.Where(variables.ContainsKey))
            {
                variables[key] = new JsonObject { ["type"] = "literal", ["value"] = "****" };
            }
        }

        if (copy["deploy"]?["registryCredentials"] is JsonObject credentials)
        {
            credentials["password"] = "****";
        }

        return copy;
    }
}

/// <summary>The result of one generation run.</summary>
public sealed class GeneratedRailwayApp
{
    public required IReadOnlyList<RailwayResource> Resources { get; init; }

    public required IReadOnlyList<RailwayDatabase> Databases { get; init; }

    /// <summary>Things that make the app undeployable as configured. Validate reports them; plan and apply refuse to go on.</summary>
    public required IReadOnlyList<string> Problems { get; init; }

    /// <summary>Things that deploy but behave differently from the AppHost.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    public required IReadOnlyList<string> Unresolved { get; init; }

    public RailwayResource? Find(string address) => Resources.FirstOrDefault(r => r.Address == address);

    /// <summary>What Deployify deploys as a unit: services, databases and buckets. Volumes go with their service.</summary>
    public IEnumerable<RailwayResource> Deployables => Resources.Where(r => r.Type != "volume");
}

/// <summary>Builds the Railway resources for an Aspire manifest.</summary>
public sealed class RailwayGenerator
{
    private const int BasePort = 8080;

    public async Task<GeneratedRailwayApp> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, RailwayTargetConfig cfg,
        Func<string, string?>? getVariable = null, CancellationToken ct = default)
    {
        getVariable ??= Environment.GetEnvironmentVariable;
        manifest = manifest.WithInferredReferences();
        var problems = new List<string>();
        var warnings = new List<string>();

        var databases = RailwayDatabases.Find(manifest, cfg, problems, warnings);
        var managed = databases.Select(d => d.Resource).ToHashSet(StringComparer.Ordinal);

        var ports = ServicePorts.Assign(manifest, BasePort);
        var resolver = new ExpressionResolver(manifest, ports, new EndpointStrategy
        {
            // Services reach each other over Railway's private network at <service>.railway.internal,
            // which Railway hands out as the RAILWAY_PRIVATE_DOMAIN variable.
            Host = name => "${{" + name + ".RAILWAY_PRIVATE_DOMAIN}}",
            Url = (res, _, scheme, port) => scheme is "http" or "https" ? $"http://${{{{{res}.RAILWAY_PRIVATE_DOMAIN}}}}:{port}" : null
        }, ParameterResolution.For(config), RailwayDatabases.Handlers(databases));

        var credentials = ReadRegistryCredentials(cfg, getVariable, problems);
        var resources = new List<RailwayResource>();
        var volumes = new List<RailwayResource>();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, resource) in manifest.Resources.Where(kv => kv.Value.IsDeployable && !managed.Contains(kv.Key)))
        {
            if (!ClaimName(name, names, problems))
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            cfg.Services.TryGetValue(name, out var serviceCfg);

            // Image
            var image = ServiceImage.For(name, resource, config);
            string? reference = null;
            if (image is null)
            {
                problems.Add($"{name}: has no image.");
            }
            else
            {
                reference = ImageReference.Format(image, ServiceImage.Tag(name, config));
                if (resource.IsBuiltImage && string.IsNullOrWhiteSpace(config.ContainerRegistry))
                {
                    problems.Add($"{name}: Railway pulls the images Deployify builds from a registry. Set ContainerRegistry " +
                                 "(for example ghcr.io/<owner>) so it can.");
                }
            }

            // Environment
            var env = new ResolvedEnvironment();
            foreach (var (key, value) in resource.Env ?? [])
            {
                env.Set(key, await resolver.ResolveAsync(value, ct));
            }

            var overridden = overrides?.Env.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
            var manifestPlain = env.Plain.Where(kv => !overridden.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            foreach (var key in RailwayDatabases.RewriteConnectionProperties(manifestPlain, databases))
            {
                env.SetPlain(key, manifestPlain[key]);
            }

            foreach (var (key, value) in overrides?.Env ?? [])
            {
                env.SetPlain(key, value);
            }

            // The environment's path wins, and "" turns the check off.
            var (httpPort, isPublic, otherPorts, tcpPublic) = Ports(name, resource, ports);
            var healthCheckPath = serviceCfg?.HealthCheckPath ?? HttpProbes.One(name, HttpProbe.Read(name, resource, label => ports[(name, label)]),
                "Railway", restarts: true, p => p.Port == httpPort && !p.Https, "the service's main HTTP port", warnings.Add)?.Path;
            if (healthCheckPath is { Length: > 0 } && httpPort is { } checkedPort && !env.Plain.ContainsKey("PORT") && !env.Secrets.ContainsKey("PORT"))
            {
                // Railway sends its health check to the port in PORT, and otherwise picks one the app doesn't listen on.
                env.SetPlain("PORT", checkedPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var variables = new JsonObject();
            foreach (var (key, value) in env.Plain.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                variables[key] = Literal(value);
            }

            foreach (var (key, value) in env.Secrets.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                variables[key] = Literal(value.ToString());
            }

            // Ports: Railway's generated domain routes public HTTP to one port; everything else is private.
            var tcpProxies = new JsonObject();
            if (tcpPublic.Count > 0 && (serviceCfg?.TcpProxy ?? true))
            {
                foreach (var binding in tcpPublic)
                {
                    tcpProxies[ports[(name, binding)].ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject();
                }
            }
            else if (tcpPublic.Count > 0)
            {
                warnings.Add($"{name}: Services.{name}.TcpProxy is false, so its external endpoint(s) {string.Join(", ", tcpPublic)} " +
                             "are reachable over the private network only.");
            }

            var publicDomain = isPublic && (serviceCfg?.PublicDomain ?? true);
            var customDomains = serviceCfg?.CustomDomains.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim().ToLowerInvariant()).Distinct().ToList() ?? [];
            if (customDomains.Count > 0 && !isPublic)
            {
                problems.Add($"{name}: Services.{name}.CustomDomains needs an external HTTP endpoint (WithExternalHttpEndpoints in the AppHost) to route to.");
                customDomains = [];
            }

            var volume = Volume(name, resource, serviceCfg, warnings);
            var replicas = overrides?.Count ?? serviceCfg?.Replicas ?? ResourceReplicas.Read(resource) ?? cfg.DefaultReplicas;
            var region = serviceCfg?.Region ?? cfg.Region;
            var deploy = new JsonObject();
            if (healthCheckPath is { Length: > 0 } path)
            {
                deploy["healthcheckPath"] = path.StartsWith('/') ? path : "/" + path;
            }

            if (region is { Length: > 0 })
            {
                deploy["multiRegionConfig"] = new JsonObject { [region] = new JsonObject { ["numReplicas"] = replicas } };
            }
            else
            {
                deploy["numReplicas"] = replicas;
            }

            if (resource.IsBuiltImage && credentials is { } c)
            {
                deploy["registryCredentials"] = new JsonObject { ["username"] = c.User, ["password"] = c.Password };
            }

            WarnAboutDifferences(name, resource, warnings);

            var node = new JsonObject
            {
                ["address"] = $"service.{name}",
                ["type"] = "service",
                ["kind"] = "docker-image",
                ["name"] = name,
                ["source"] = new JsonObject { ["type"] = "image", ["image"] = reference ?? "" },
                ["deploy"] = deploy,
                ["variables"] = variables
            };
            if (tcpProxies.Count > 0)
            {
                node["networking"] = new JsonObject { ["tcpProxies"] = tcpProxies };
            }

            if (volume is { } v)
            {
                node["volumeAttachments"] = new JsonObject
                {
                    [v.Name] = new JsonObject { ["volume"] = $"volume.{v.Name}", ["mountPath"] = v.MountPath }
                };
                volumes.Add(new RailwayResource
                {
                    Name = v.Name,
                    Type = "volume",
                    Node = new JsonObject { ["address"] = $"volume.{v.Name}", ["type"] = "volume", ["name"] = v.Name, ["config"] = new JsonObject() },
                    Description = $"volume of {name}, at {v.MountPath}"
                });
            }

            var buckets = cfg.Buckets
                .Where(b => b.Value.Services.Contains(name, StringComparer.Ordinal))
                .Select(b => (Bucket: b.Key, Prefix: b.Value.VariablePrefix))
                .ToList();

            resources.Add(new RailwayResource
            {
                Name = name,
                Type = "service",
                Node = node,
                SecretVariables = env.Secrets.Keys.ToHashSet(StringComparer.Ordinal),
                PublicPort = publicDomain ? httpPort : null,
                CustomDomains = customDomains,
                VolumeName = volume?.Name,
                Buckets = buckets,
                Image = reference,
                Replicas = replicas,
                Region = region,
                Ports = [.. new[] { httpPort }.OfType<int>().Concat(otherPorts).Distinct().Select(p => p.ToString())],
                DisplayEnv = WithBuckets(env.ForDisplay(), buckets),
                // A service that uses a bucket depends on it: its credentials exist only once the bucket does.
                Dependencies = [.. resource.References?.Select(r => r.Name) ?? [], .. buckets.Select(b => b.Bucket)],
                Description = publicDomain ? $"service, public on a Railway domain (port {httpPort})"
                    : httpPort is not null || otherPorts.Count > 0 ? "service, private network only"
                    : "worker"
            });
        }

        foreach (var db in databases)
        {
            if (!ClaimName(db.Resource, names, problems))
            {
                continue;
            }

            resources.Add(new RailwayResource
            {
                Name = db.Resource,
                Type = "database",
                Node = new JsonObject
                {
                    ["address"] = $"database.{db.Resource}",
                    ["type"] = "database",
                    ["kind"] = "database",
                    ["engine"] = db.Engine,
                    ["name"] = db.Resource,
                    ["image"] = db.Image,
                    ["output"] = db.Output,
                    ["source"] = new JsonObject { ["type"] = "image", ["image"] = db.Image }
                },
                Image = db.Image,
                Ports = [db.Port],
                Description = $"Railway {db.Display} database"
            });
        }

        // Volumes after the services that mount them; Railway's change set creates them first.
        foreach (var volume in volumes)
        {
            if (ClaimName(volume.Name, names, problems))
            {
                resources.Add(volume);
            }
        }

        AddBuckets(cfg, resources, names, problems);

        if (resources.Count == 0)
        {
            problems.Add("The manifest has nothing to deploy to Railway.");
        }

        return new GeneratedRailwayApp
        {
            Resources = resources,
            Databases = databases,
            Problems = problems,
            Warnings = warnings,
            Unresolved = [.. resolver.Unresolved]
        };
    }

    /// <summary>
    /// Writes the resources with secrets masked to <c>railway.{environment}.json</c>. It carries no
    /// secret values, so the file is safe to keep and review.
    /// </summary>
    public static async Task<string> WriteAsync(
        GeneratedRailwayApp app, RailwayTargetConfig cfg, string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, $"railway.{FileSafe(cfg.EffectiveEnvironment)}.json");
        var document = new JsonObject
        {
            ["environment"] = cfg.EffectiveEnvironment,
            ["partial"] = cfg.Partial,
            ["resources"] = new JsonArray([.. app.Resources.Select(r =>
            {
                var node = r.DisplayNode();
                if (r.PublicPort is { } port)
                {
                    node["publicDomain"] = new JsonObject { ["targetPort"] = port };
                }

                return (JsonNode)node;
            })])
        };
        var json = document.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            // Connection strings carry '&' and '+'; keep them readable in a file that is never embedded in HTML.
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false), ct);
        return path;
    }

    /// <summary>
    /// The Railway volume of a container: its first volume in the AppHost, named
    /// <c>{service}-data</c>. Railway mounts one volume per service, so further volumes and bind
    /// mounts are dropped with a warning.
    /// </summary>
    private static (string Name, string MountPath)? Volume(
        string name, AspireResource resource, RailwayServiceConfig? serviceCfg, List<string> warnings)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return null;
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == JsonValueKind.Array && binds.GetArrayLength() > 0)
        {
            warnings.Add($"{name}: Railway can't mount files from your machine, so its bind mounts are dropped.");
        }

        if (!ext.TryGetValue("volumes", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            return null;
        }

        var volumes = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object).ToList();
        if (volumes.Count > 1)
        {
            warnings.Add($"{name}: Railway mounts one volume per service; only the first of its {volumes.Count} volumes is kept.");
        }

        var target = serviceCfg?.VolumeMountPath is { Length: > 0 } configured
            ? configured
            : volumes[0].TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(target))
        {
            warnings.Add($"{name}: its volume has no target path, so it isn't mounted. Set Services.{name}.VolumeMountPath.");
            return null;
        }

        return ($"{name}-data", target);
    }

    private static void AddBuckets(RailwayTargetConfig cfg, List<RailwayResource> resources, Dictionary<string, string> names, List<string> problems)
    {
        var services = resources.Where(r => r.Type == "service").Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (bucket, settings) in cfg.Buckets.OrderBy(b => b.Key, StringComparer.Ordinal))
        {
            if (settings.Region is not ("sjc" or "iad" or "ams" or "sin"))
            {
                problems.Add($"bucket {bucket}: Region must be sjc, iad, ams or sin, not '{settings.Region}'.");
                continue;
            }

            foreach (var missing in settings.Services.Where(s => !services.Contains(s)))
            {
                problems.Add($"bucket {bucket}: '{missing}' isn't a service Deployify deploys to Railway.");
            }

            if (!ClaimName(bucket, names, problems))
            {
                continue;
            }

            resources.Add(new RailwayResource
            {
                Name = bucket,
                Type = "bucket",
                Node = new JsonObject
                {
                    ["address"] = $"bucket.{bucket}",
                    ["type"] = "bucket",
                    ["name"] = bucket,
                    ["config"] = new JsonObject { ["region"] = settings.Region }
                },
                Description = $"Railway bucket ({settings.Region})",
                Dependencies = []
            });
        }

        foreach (var service in resources.Where(r => r.Buckets.Count > 1))
        {
            foreach (var clash in service.Buckets.GroupBy(b => b.Prefix).Where(g => g.Count() > 1))
            {
                problems.Add($"{service.Name}: buckets {string.Join(" and ", clash.Select(b => b.Bucket))} both use the variable prefix " +
                             $"'{clash.Key}'. Give each its own Buckets.<name>.VariablePrefix.");
            }
        }
    }

    /// <summary>The names of the bucket variables a service gets, for display.</summary>
    public static IEnumerable<string> BucketVariables(string prefix)
        => [$"{prefix}ENDPOINT_URL", $"{prefix}ACCESS_KEY_ID", $"{prefix}SECRET_ACCESS_KEY", $"{prefix}REGION", $"{prefix}BUCKET"];

    private static Dictionary<string, string> WithBuckets(Dictionary<string, string> env, IReadOnlyList<(string Bucket, string Prefix)> buckets)
    {
        foreach (var (bucket, prefix) in buckets)
        {
            foreach (var key in BucketVariables(prefix))
            {
                env[key] = $"(from bucket {bucket})";
            }
        }

        return env;
    }

    private static string FileSafe(string name)
        => new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-')]);

    private static JsonObject Literal(string value) => new() { ["type"] = "literal", ["value"] = value };

    private static bool ClaimName(string name, Dictionary<string, string> names, List<string> problems)
    {
        if (names.TryGetValue(name, out var other))
        {
            problems.Add($"{name} and {other} differ only in case; Railway service names must differ. Rename one of them.");
            return false;
        }

        names[name] = name;
        return true;
    }

    private static (string User, string Password)? ReadRegistryCredentials(
        RailwayTargetConfig cfg, Func<string, string?> getVariable, List<string> problems)
    {
        if (cfg.RegistryCredentialsVariable is not { Length: > 0 } variable)
        {
            return null;
        }

        var value = getVariable(variable);
        if (string.IsNullOrWhiteSpace(value))
        {
            problems.Add($"{variable} isn't set: put the registry user and password in it as username:password.");
            return null;
        }

        var colon = value.IndexOf(':');
        if (colon <= 0 || colon == value.Length - 1)
        {
            problems.Add($"{variable} must hold username:password.");
            return null;
        }

        return (value[..colon], value[(colon + 1)..]);
    }

    /// <summary>
    /// The port that serves HTTP, whether it is external, the other ports, and external non-HTTP
    /// bindings. A project's https binding is left out when it has an http one: nothing listens on it.
    /// </summary>
    private static (int? HttpPort, bool IsPublic, List<int> Others, List<string> TcpPublic) Ports(
        string name, AspireResource resource, IReadOnlyDictionary<(string, string), int> ports)
    {
        var bindings = resource.Bindings ?? [];
        var hasHttp = bindings.Any(b => b.Value.Scheme == "http");
        var usable = bindings.Where(b => !(resource.IsProject && hasHttp && b.Value.Scheme == "https")).ToList();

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
        var tcpPublic = usable.Where(b => b.Value.IsExternal && !b.Value.IsHttp).Select(b => b.Key).ToList();

        return (httpPort, http?.Value.IsExternal == true, others, tcpPublic);
    }

    private static void WarnAboutDifferences(string name, AspireResource resource, List<string> warnings)
    {
        if (resource.ExtensionData is { } ext)
        {
            if (ext.TryGetValue("args", out var args) && args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0)
            {
                warnings.Add($"{name}: its container args aren't passed on; Railway runs the image's own command. " +
                             "Bake the arguments into the image to keep them.");
            }

        }

        if (resource.HasDaprSidecar)
        {
            warnings.Add($"{name}: Railway has no Dapr sidecars; it is deployed without one.");
        }
    }
}
