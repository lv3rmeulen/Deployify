using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Fly;

/// <summary>A volume each Machine of an app gets.</summary>
public sealed record DesiredVolume(string Name, string MountPath, int SizeGB);

/// <summary>An image Deployify built, to copy into Fly's registry before the app runs it.</summary>
public sealed record ImageCopy(string SourceRepository, string Tag, string? Digest, string TargetRepository);

/// <summary>One manifest resource and the Fly app it becomes.</summary>
public sealed class DesiredApp
{
    /// <summary>Machine metadata: the owner (the name prefix without its dash).</summary>
    public const string OwnerKey = "deployify_owner";

    /// <summary>Machine metadata: the Aspire resource.</summary>
    public const string ResourceKey = "deployify_resource";

    /// <summary>Machine metadata: the hash of the config Deployify gave the Machine, to tell when it changed.</summary>
    public const string ConfigKey = "deployify_config";

    /// <summary>Machine metadata: what the Machine is for, when it isn't one of the app's own (a release command).</summary>
    public const string RoleKey = "deployify_role";

    public required string Resource { get; init; }

    /// <summary>The app's name on Fly, also its hostname: <c>{name}.fly.dev</c>, <c>{name}.flycast</c>.</summary>
    public required string Name { get; init; }

    public required FlyExposure Exposure { get; init; }

    /// <summary>The image the Machines run.</summary>
    public required string Image { get; init; }

    /// <summary>Set when the image is copied into Fly's registry first.</summary>
    public ImageCopy? Copy { get; init; }

    public required int Instances { get; init; }

    /// <summary>The regions the Machines are spread over, in turn.</summary>
    public required IReadOnlyList<string> Regions { get; init; }

    public required string CpuKind { get; init; }
    public required int Cpus { get; init; }
    public required int MemoryMb { get; init; }

    /// <summary>Plain environment variables, in the Machine config.</summary>
    public required IReadOnlyDictionary<string, string> Env { get; init; }

    /// <summary>Variables that hold a secret, set as app secrets.</summary>
    public required IReadOnlyDictionary<string, string> Secrets { get; init; }

    /// <summary>Every variable, secrets masked.</summary>
    public required IReadOnlyDictionary<string, string> DisplayEnv { get; init; }

    /// <summary>The ports the app listens on; Fly Proxy forwards each one.</summary>
    public IReadOnlyList<int> Ports { get; init; } = [];

    /// <summary>The ports in <see cref="Ports"/> that speak HTTP.</summary>
    public IReadOnlySet<int> HttpPorts { get; init; } = new HashSet<int>();

    /// <summary>The port public HTTPS traffic goes to.</summary>
    public int? HttpPort { get; init; }

    /// <summary>The HTTP check Fly runs on every Machine, or null.</summary>
    public FlyHealthCheck? HealthCheck { get; init; }

    public FlyAutoStop AutoStop { get; init; }

    public int? MinMachinesRunning { get; init; }

    public DesiredVolume? Volume { get; init; }

    public IReadOnlyList<string> CustomDomains { get; init; } = [];

    /// <summary>The release command's words, or null.</summary>
    public IReadOnlyList<string>? ReleaseCommand { get; init; }

    public IReadOnlyList<string>? Entrypoint { get; init; }

    public IReadOnlyList<string>? Cmd { get; init; }

    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>The owner written into every Machine's metadata.</summary>
    public required string Owner { get; init; }

    /// <summary>How many Machines go to each region: <see cref="Instances"/> spread over <see cref="Regions"/> in turn.</summary>
    public IReadOnlyDictionary<string, int> MachinesPerRegion
        => Enumerable.Range(0, Instances).Select(i => Regions[i % Regions.Count])
            .GroupBy(r => r, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    /// <summary>The Machine config without metadata or mounts, which <see cref="ConfigHash"/> is taken over.</summary>
    private JsonObject BaseConfig()
    {
        var config = new JsonObject
        {
            ["image"] = Image,
            ["env"] = new JsonObject([.. Env.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => KeyValuePair.Create(e.Key, (JsonNode?)JsonValue.Create(e.Value)))]),
            ["guest"] = new JsonObject { ["cpu_kind"] = CpuKind, ["cpus"] = Cpus, ["memory_mb"] = MemoryMb }
        };

        if (Entrypoint is not null || Cmd is not null)
        {
            var init = new JsonObject();
            if (Entrypoint is not null)
            {
                init["entrypoint"] = Strings(Entrypoint);
            }

            if (Cmd is not null)
            {
                init["cmd"] = Strings(Cmd);
            }

            config["init"] = init;
        }

        if (Exposure != FlyExposure.None && Ports.Count > 0)
        {
            config["services"] = new JsonArray([.. Services()]);
        }

        if (HealthCheck is { } check)
        {
            var http = new JsonObject { ["type"] = "http", ["port"] = check.Port, ["method"] = "GET", ["path"] = check.Path };
            if (check.Https)
            {
                http["protocol"] = "https";
                http["tls_skip_verify"] = true;
            }

            http["interval"] = check.Interval;
            http["timeout"] = check.Timeout;
            http["grace_period"] = check.GracePeriod;
            config["checks"] = new JsonObject { ["http"] = http };
        }

        return config;
    }

    private IEnumerable<JsonNode> Services()
    {
        foreach (var port in Ports)
        {
            var http = HttpPorts.Contains(port);
            var ports = new JsonArray();
            if (Exposure == FlyExposure.Public && port == HttpPort)
            {
                ports.Add(new JsonObject { ["port"] = 80, ["handlers"] = Strings(["http"]), ["force_https"] = true });
                ports.Add(new JsonObject { ["port"] = 443, ["handlers"] = Strings(["tls", "http"]) });
            }

            if (port is not (80 or 443) || Exposure != FlyExposure.Public)
            {
                ports.Add(new JsonObject { ["port"] = port, ["handlers"] = Strings(http ? ["http"] : []) });
            }

            var service = new JsonObject
            {
                ["protocol"] = "tcp",
                ["internal_port"] = port,
                ["ports"] = ports,
                ["autostop"] = AutoStop.ToString().ToLowerInvariant(),
                ["autostart"] = true
            };
            if (AutoStop != FlyAutoStop.Off && MinMachinesRunning is { } min)
            {
                service["min_machines_running"] = min;
            }

            yield return service;
        }
    }

    /// <summary>A hash of everything Deployify sets in the Machine config, to tell when a Machine runs an older one.</summary>
    public string ConfigHash
    {
        get
        {
            var config = BaseConfig();
            if (Volume is { } volume)
            {
                config["mount_path"] = volume.MountPath;
            }

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(config.ToJsonString()));
            return Convert.ToHexStringLower(bytes)[..16];
        }
    }

    /// <summary>The Machine config, with the volume to mount when the app has one.</summary>
    public JsonObject MachineConfig(string? volumeId = null)
    {
        var config = BaseConfig();
        config["metadata"] = new JsonObject
        {
            [OwnerKey] = Owner,
            [ResourceKey] = Resource,
            [ConfigKey] = ConfigHash
        };
        if (Volume is { } volume && volumeId is not null)
        {
            config["mounts"] = new JsonArray(new JsonObject { ["volume"] = volumeId, ["path"] = volume.MountPath });
        }

        return config;
    }

    /// <summary>
    /// The config of a temporary Machine that runs the release command: the new image and
    /// variables, no services or volume, and no restart. Deployify destroys it once it has read
    /// the exit code.
    /// </summary>
    public JsonObject ReleaseConfig()
    {
        var config = BaseConfig();
        config.Remove("services");
        config.Remove("checks");
        config["init"] = new JsonObject { ["exec"] = Strings(ReleaseCommand ?? []) };
        config["restart"] = new JsonObject { ["policy"] = "no" };
        config["metadata"] = new JsonObject { [OwnerKey] = Owner, [ResourceKey] = Resource, [RoleKey] = "release" };
        return config;
    }

    /// <summary>The Machine config of a canary: the new config, marked so a leftover one is recognized and removed.</summary>
    public JsonObject CanaryConfig()
    {
        var config = MachineConfig();
        config["metadata"]![RoleKey] = "canary";
        return config;
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)JsonValue.Create(v))]);
}

/// <summary>The result of one generation run.</summary>
public sealed class GeneratedFly
{
    public required string Org { get; init; }
    public required string Prefix { get; init; }
    public required string PrimaryRegion { get; init; }
    public required FlyUpdateStrategy Strategy { get; init; }

    public required IReadOnlyList<DesiredApp> Apps { get; init; }

    public required IReadOnlyList<FlyDatabase> Databases { get; init; }

    /// <summary>Things that make the deployment wrong or impossible. Validate reports them; plan and apply refuse to go on.</summary>
    public required IReadOnlyList<string> Problems { get; init; }

    /// <summary>Things that deploy but behave differently from the AppHost.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    public required IReadOnlyList<string> Unresolved { get; init; }

    public string FileName => $"{Prefix.TrimEnd('-')}.fly.json";

    /// <summary>Indented, and without escaping the placeholders' angle brackets: the file is for people to read.</summary>
    public static JsonSerializerOptions FileJsonOptions { get; } = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>What will be deployed, secrets masked, for the file Deployify writes.</summary>
    public JsonObject ToDisplayJson() => new()
    {
        ["org"] = Org,
        ["primaryRegion"] = PrimaryRegion,
        ["strategy"] = Strategy.ToString(),
        ["apps"] = new JsonArray([.. Apps.Select(a =>
        {
            var node = new JsonObject
            {
                ["name"] = a.Name,
                ["resource"] = a.Resource,
                ["expose"] = a.Exposure.ToString(),
                ["image"] = a.Image,
                ["instances"] = a.Instances,
                ["regions"] = new JsonArray([.. a.Regions.Select(r => (JsonNode)JsonValue.Create(r))]),
                ["vm"] = $"{a.CpuKind}-cpu-{a.Cpus}x, {a.MemoryMb} MB"
            };
            if (a.Copy is { } copy)
            {
                node["copiedFrom"] = copy.Digest is null ? $"{copy.SourceRepository}:{copy.Tag}" : $"{copy.SourceRepository}@{copy.Digest}";
            }

            if (a.Ports.Count > 0)
            {
                node["ports"] = new JsonArray([.. a.Ports.Select(p => (JsonNode)JsonValue.Create(p))]);
            }

            if (a.HealthCheck is not null)
            {
                node["healthCheckPath"] = a.HealthCheck.Path;
            }

            if (a.AutoStop != FlyAutoStop.Off)
            {
                node["autoStop"] = a.AutoStop.ToString();
            }

            if (a.ReleaseCommand is not null)
            {
                node["releaseCommand"] = string.Join(' ', a.ReleaseCommand);
            }

            if (a.Volume is { } volume)
            {
                node["volume"] = new JsonObject { ["name"] = volume.Name, ["mountPath"] = volume.MountPath, ["sizeGB"] = volume.SizeGB };
            }

            if (a.CustomDomains.Count > 0)
            {
                node["customDomains"] = new JsonArray([.. a.CustomDomains.Select(d => (JsonNode)JsonValue.Create(d))]);
            }

            node["env"] = new JsonObject([.. a.DisplayEnv.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => KeyValuePair.Create(e.Key, (JsonNode?)JsonValue.Create(e.Value)))]);
            return (JsonNode)node;
        })]),
        ["databases"] = new JsonArray([.. Databases.Select(d =>
        {
            var node = new JsonObject
            {
                ["name"] = d.Name,
                ["resource"] = d.Resource,
                ["kind"] = "managedPostgres",
                ["plan"] = d.Plan,
                ["region"] = d.Region,
                ["databases"] = new JsonArray([.. d.DatabaseNames.Select(n => (JsonNode)JsonValue.Create(n))])
            };
            if (d.Version is not null)
            {
                node["version"] = d.Version;
            }

            return (JsonNode)node;
        })])
    };
}

/// <summary>What generation knows about the live organization: how to reach the databases.</summary>
public sealed class FlyKnownState
{
    public static readonly FlyKnownState None = new();

    /// <summary>Each existing database's connection, by resource name.</summary>
    public IReadOnlyDictionary<string, FlyDbConnection> Connections { get; init; } = new Dictionary<string, FlyDbConnection>();
}

/// <summary>Builds the Fly apps and databases for an Aspire manifest.</summary>
public sealed class FlyGenerator
{
    private const int BasePort = 8080;

    public async Task<GeneratedFly> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, FlyTargetConfig cfg, FlyKnownState? known = null,
        CancellationToken ct = default)
    {
        known ??= FlyKnownState.None;
        manifest = manifest.WithInferredReferences();
        var problems = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(cfg.Project) && string.IsNullOrWhiteSpace(cfg.NamePrefix))
        {
            problems.Add("Set TargetConfig.fly.Project: Fly app names are global across all of Fly, so app names start with it " +
                         "({project}-{environment}-{resource}). Or set NamePrefix yourself.");
        }

        if (!IsRegion(cfg.PrimaryRegion))
        {
            problems.Add($"PrimaryRegion '{cfg.PrimaryRegion}' isn't a Fly region code such as ams, iad or syd.");
        }

        if (!string.IsNullOrEmpty(config.ContainerRegistry) && FlyNames.IsFlyRegistry(config.ContainerRegistry) &&
            manifest.Resources.Values.Any(r => r.IsDeployable && r.IsBuiltImage))
        {
            problems.Add($"ContainerRegistry can't be {FlyNames.Registry}: it holds one repository per app, named after the app. " +
                         "Set ContainerRegistry to the registry Deployify pushes to (for example ghcr.io/<owner>); with " +
                         "Images set to FlyRegistry (the default), apply copies each image into registry.fly.io itself.");
        }

        var databases = FlyDatabases.Find(manifest, cfg, problems)
            .Select(d => known.Connections.TryGetValue(d.Resource, out var c) ? d with { Connection = c } : d)
            .ToList();
        var managed = databases.Select(d => d.Resource).ToHashSet(StringComparer.Ordinal);

        var ports = ServicePorts.Assign(manifest, BasePort);
        var resolver = new ExpressionResolver(manifest, ports, new EndpointStrategy
        {
            // Apps reach each other through Fly Proxy on the private network: http://<app>.flycast:<port>.
            Host = res => cfg.NameOf(res) + ".flycast",
            Url = (res, _, scheme, port) => scheme is "http" or "https" ? $"http://{cfg.NameOf(res)}.flycast:{port}" : null
        }, ParameterResolution.For(config), FlyDatabases.Handlers(databases));

        var workloads = manifest.Resources
            .Where(kv => kv.Value.IsDeployable && !managed.Contains(kv.Key))
            .ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var db in databases)
        {
            names[db.Name] = db.Resource;
            if (!FlyNames.IsValidApp(db.Name))
            {
                problems.Add($"{db.Resource}: '{db.Name}' is too long for Fly (at most {FlyNames.MaxAppName} characters); shorten Project or NamePrefix.");
            }
        }

        var apps = new List<DesiredApp>();
        foreach (var (name, resource) in workloads)
        {
            var appName = cfg.NameOf(name);
            if (names.TryGetValue(appName, out var other))
            {
                problems.Add($"{name} and {other} both become '{appName}' on Fly; rename one of them.");
                continue;
            }

            names[appName] = name;
            if (!FlyNames.IsValidApp(appName))
            {
                problems.Add($"{name}: '{appName}' isn't a valid Fly app name (at most {FlyNames.MaxAppName} lowercase letters, digits and dashes); " +
                             "shorten Project or NamePrefix.");
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            cfg.Services.TryGetValue(name, out var appCfg);

            // Image
            var image = ServiceImage.For(name, resource, config);
            string runs = "";
            ImageCopy? copy = null;
            if (image is null)
            {
                problems.Add($"{name}: has no image.");
            }
            else if (resource.IsBuiltImage && cfg.Images == FlyImageSource.FlyRegistry && !FlyNames.IsFlyRegistry(image))
            {
                var (_, _, digest) = FlyNames.SplitImage(image);
                var tag = ServiceImage.Tag(name, config);
                var target = $"{FlyNames.Registry}/{appName}";
                copy = new ImageCopy(ServiceImage.Repository(name, config), tag, digest, target);
                runs = digest is null ? $"{target}:{tag}" : $"{target}@{digest}";
            }
            else
            {
                runs = FlyNames.ImagePath(image, resource.IsBuiltImage ? ServiceImage.Tag(name, config) : null);
            }

            // Environment
            var env = new ResolvedEnvironment();
            foreach (var (key, value) in resource.Env ?? new Dictionary<string, string>())
            {
                env.Set(key, await resolver.ResolveAsync(value, ct));
            }

            var overridden = overrides?.Env.Keys.ToHashSet(StringComparer.Ordinal) ?? [];
            FlyDatabases.RewriteConnectionProperties(env, databases, overridden);
            foreach (var (key, value) in overrides?.Env ?? new Dictionary<string, string>())
            {
                env.SetPlain(key, value);
            }

            foreach (var key in env.Plain.Keys.Concat(env.Secrets.Keys).Where(k => !EnvKey.IsValid(k)))
            {
                problems.Add($"{name}: environment variable '{key}' isn't a valid name (letters, digits and '_', not starting with a digit).");
            }

            foreach (var key in env.Plain.Keys.Concat(env.Secrets.Keys).Where(k => k.StartsWith("FLY_", StringComparison.Ordinal)))
            {
                warnings.Add($"{name}: Fly sets {key} itself in every Machine; the AppHost's value may be replaced.");
            }

            // Ports and exposure
            var (httpBinding, httpPort, otherPorts, httpPorts) = Ports(name, resource, ports);
            var allPorts = new[] { httpPort }.OfType<int>().Concat(otherPorts).Distinct().ToList();
            var exposure = appCfg?.Expose
                           ?? (httpBinding is { IsExternal: true } ? FlyExposure.Public
                               : allPorts.Count > 0 ? FlyExposure.Private
                               : FlyExposure.None);
            if (exposure == FlyExposure.Public)
            {
                if (httpPort is null)
                {
                    problems.Add($"{name}: a public app needs an HTTP endpoint; set Services.{name}.Expose to \"Private\" or \"None\".");
                }

                var exposed = allPorts.Where(p => p != httpPort).ToList();
                if (exposed.Count > 0)
                {
                    warnings.Add($"{name}: Fly routes every service of a public app on its public addresses, so port(s) " +
                                 $"{string.Join(", ", exposed)} are public too, not only HTTPS.");
                }

                if (exposed.Any(p => p is 80 or 443))
                {
                    problems.Add($"{name}: listens on port 80 or 443 besides its HTTP endpoint, which a public app uses for HTTPS.");
                }
            }
            else if (exposure == FlyExposure.Private && allPorts.Count == 0)
            {
                problems.Add($"{name}: a private app needs an endpoint for Fly Proxy to forward to; set Services.{name}.Expose to \"None\".");
            }

            // Machines
            var instances = overrides?.Count ?? appCfg?.Instances ?? ResourceReplicas.Read(resource) ?? cfg.DefaultInstances;
            if (instances < 1)
            {
                problems.Add($"{name}: needs at least one Machine; to stop idle Machines, set Services.{name}.AutoStop instead.");
            }

            var regions = appCfg?.Regions is { Count: > 0 } r ? r : [cfg.PrimaryRegion];
            foreach (var region in regions.Where(rg => !IsRegion(rg)))
            {
                problems.Add($"{name}: '{region}' isn't a Fly region code such as ams, iad or syd.");
            }

            var cpuKind = appCfg?.CpuKind ?? cfg.DefaultCpuKind;
            var cpus = appCfg?.Cpus ?? cfg.DefaultCpus;
            var memory = appCfg?.MemoryMb ?? cfg.DefaultMemoryMb;
            CheckGuest(name, cpuKind, cpus, memory, problems);

            var volume = Volume(name, resource, appCfg, warnings);
            if (volume is not null)
            {
                if (cfg.Strategy == FlyUpdateStrategy.BlueGreen)
                {
                    problems.Add($"{name}: has a volume, and a volume belongs to one Machine, so it can't be deployed BlueGreen; " +
                                 "use Rolling for this environment.");
                }
                else if (cfg.Strategy == FlyUpdateStrategy.Canary)
                {
                    warnings.Add($"{name}: has a volume, so it gets a rolling update instead of a canary.");
                }

                if (instances > 1)
                {
                    warnings.Add($"{name}: each of its {instances} Machines gets a volume of its own; they don't share data.");
                }
            }

            var domains = appCfg?.CustomDomains ?? [];
            if (domains.Count > 0 && exposure != FlyExposure.Public)
            {
                problems.Add($"{name}: only a public app has custom domains.");
            }

            if (appCfg?.HealthCheckPath is { Length: > 0 } && httpPort is null)
            {
                problems.Add($"{name}: HealthCheckPath needs an HTTP endpoint to check.");
            }

            // The environment's path wins, and "" turns the check off.
            var healthCheck = appCfg?.HealthCheckPath switch
            {
                null => FlyHealthCheck.From(name, HttpProbe.Read(name, resource, label => ports[(name, label)]), warnings),
                "" => null,
                var path => httpPort is { } checkedPort ? new FlyHealthCheck(checkedPort, path) : null
            };

            if (appCfg?.AutoStop is { } stop && stop != FlyAutoStop.Off && exposure == FlyExposure.None)
            {
                warnings.Add($"{name}: AutoStop only stops Machines that Fly Proxy sends traffic to; this app has none, so it is ignored.");
            }

            IReadOnlyList<string>? release = null;
            if (appCfg?.ReleaseCommand is { Length: > 0 } command)
            {
                try
                {
                    release = FlyNames.SplitCommand(command);
                }
                catch (FormatException ex)
                {
                    problems.Add($"{name}: ReleaseCommand: {ex.Message}");
                }
            }

            var (entrypoint, cmd) = await CommandAsync(name, resource, resolver, problems, ct);
            if (resource.HasDaprSidecar)
            {
                warnings.Add($"{name}: Fly has no Dapr sidecars; it is deployed without one.");
            }

            apps.Add(new DesiredApp
            {
                Resource = name,
                Name = appName,
                Exposure = exposure,
                Image = runs,
                Copy = copy,
                Instances = Math.Max(instances, 1),
                Regions = regions,
                CpuKind = cpuKind,
                Cpus = cpus,
                MemoryMb = memory,
                Env = new SortedDictionary<string, string>(env.Plain, StringComparer.Ordinal),
                Secrets = new SortedDictionary<string, string>(env.Secrets.ToDictionary(s => s.Key, s => s.Value.ToString()), StringComparer.Ordinal),
                DisplayEnv = ResolvedEnvironment.ForDisplay(env.Plain, env.Secrets),
                Ports = exposure == FlyExposure.None ? [] : allPorts,
                HttpPorts = httpPorts,
                HttpPort = httpPort,
                HealthCheck = healthCheck,
                AutoStop = exposure == FlyExposure.None ? FlyAutoStop.Off : appCfg?.AutoStop ?? FlyAutoStop.Off,
                MinMachinesRunning = appCfg?.MinMachinesRunning,
                Volume = volume,
                CustomDomains = exposure == FlyExposure.Public ? domains : [],
                ReleaseCommand = release,
                Entrypoint = entrypoint,
                Cmd = cmd,
                Dependencies = resource.References?.Select(rf => rf.Name).ToList() ?? [],
                Owner = cfg.Owner
            });
        }

        foreach (var adopt in cfg.Adopt.Where(a => !manifest.Resources.ContainsKey(a)))
        {
            warnings.Add($"Adopt lists '{adopt}', which isn't a resource in the AppHost.");
        }

        foreach (var service in cfg.Services.Keys.Where(s => !apps.Any(a => a.Resource == s)))
        {
            warnings.Add($"Services lists '{service}', which isn't an app Deployify deploys to Fly.");
        }

        if (apps.Count == 0)
        {
            problems.Add("The manifest has nothing for Fly to run: no project or container to deploy as an app.");
        }

        return new GeneratedFly
        {
            Org = cfg.Org,
            Prefix = cfg.EffectivePrefix,
            PrimaryRegion = cfg.PrimaryRegion,
            Strategy = cfg.Strategy,
            Apps = apps,
            Databases = databases,
            Problems = problems,
            Warnings = warnings,
            Unresolved = [.. resolver.Unresolved]
        };
    }

    /// <summary>
    /// Writes what will be deployed, secrets masked, so the file is safe to keep and review, and a
    /// <c>fly.toml</c> per app under <c>fly/</c> for deploying it with flyctl instead.
    /// </summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(GeneratedFly fly, string outputDirectory, CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, fly.FileName);
        var json = fly.ToDisplayJson().ToJsonString(GeneratedFly.FileJsonOptions);
        await File.WriteAllTextAsync(path, json + "\n", new UTF8Encoding(false), ct);
        var written = new List<string> { path };

        var tomlDirectory = Path.Combine(outputDirectory, "fly");
        Directory.CreateDirectory(tomlDirectory);
        foreach (var app in fly.Apps)
        {
            var tomlPath = Path.Combine(tomlDirectory, $"{app.Name}.fly.toml");
            await File.WriteAllTextAsync(tomlPath, FlyToml.Write(app, fly), new UTF8Encoding(false), ct);
            written.Add(tomlPath);
        }

        return written;
    }

    private static bool IsRegion(string region) => region.Length == 3 && region.All(char.IsAsciiLetterLower);

    private static void CheckGuest(string name, string cpuKind, int cpus, int memory, List<string> problems)
    {
        if (cpuKind is not ("shared" or "performance"))
        {
            problems.Add($"{name}: CpuKind is '{cpuKind}'; use shared or performance.");
            return;
        }

        int[] counts = [1, 2, 4, 6, 8, 10, 12, 14, 16];
        if (!counts.Contains(cpus))
        {
            problems.Add($"{name}: {cpus} CPUs isn't a Machine size; use 1, 2, 4, 6, 8, 10, 12, 14 or 16.");
            return;
        }

        var (step, perCpuMin, perCpuMax) = cpuKind == "shared" ? (256, 256, 2048) : (1024, 2048, 8192);
        if (memory % step != 0 || memory < perCpuMin * cpus || memory > perCpuMax * cpus)
        {
            problems.Add($"{name}: {memory} MB doesn't fit {cpus} {cpuKind} CPU(s): use a multiple of {step} MB between " +
                         $"{perCpuMin * cpus} and {perCpuMax * cpus} MB.");
        }
    }

    /// <summary>
    /// The container's entrypoint and args, which a Machine runs instead of the image's own. An
    /// argument that holds a secret can't go into the Machine config, which anyone in the
    /// organization can read.
    /// </summary>
    private static async Task<(IReadOnlyList<string>? Entrypoint, IReadOnlyList<string>? Cmd)> CommandAsync(
        string name, AspireResource resource, ExpressionResolver resolver, List<string> problems, CancellationToken ct)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return (null, null);
        }

        IReadOnlyList<string>? entrypoint = ext.TryGetValue("entrypoint", out var e) && e.ValueKind == JsonValueKind.String &&
                                            e.GetString() is { Length: > 0 } ep
            ? [ep]
            : null;

        List<string>? cmd = null;
        if (ext.TryGetValue("args", out var args) && args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0)
        {
            cmd = [];
            foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String))
            {
                var value = await resolver.ResolveAsync(arg.GetString()!, ct);
                if (value.IsSecret)
                {
                    problems.Add($"{name}: an argument holds a secret, and a Machine's command is visible to everyone in the organization. " +
                                 "Pass it in an environment variable instead.");
                    return (entrypoint, null);
                }

                cmd.Add(value.ToString());
            }
        }

        return (entrypoint, cmd);
    }

    /// <summary>
    /// The binding that serves HTTP, the ports everything else listens on, and which ports speak
    /// HTTP. A project's https binding is left out when it has an http one: nothing listens on
    /// it (no certificate), and Fly terminates TLS.
    /// </summary>
    private static (AspireBinding? Http, int? HttpPort, List<int> Others, HashSet<int> HttpPorts) Ports(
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
        var httpPorts = usable.Where(b => b.Value.IsHttp && b.Value.Scheme != "https").Select(b => ports[(name, b.Key)]).ToHashSet();

        return (http?.Value, httpPort, others, httpPorts);
    }

    /// <summary>
    /// The volume of a resource with a volume in the AppHost. A Machine mounts one volume, so
    /// further volumes and bind mounts are dropped with a warning.
    /// </summary>
    private static DesiredVolume? Volume(string name, AspireResource resource, FlyServiceConfig? appCfg, List<string> warnings)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return null;
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == JsonValueKind.Array && binds.GetArrayLength() > 0)
        {
            warnings.Add($"{name}: Fly can't mount files from your machine, so its bind mounts are dropped.");
        }

        if (!ext.TryGetValue("volumes", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            return null;
        }

        var volumes = list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object).ToList();
        if (volumes.Count > 1)
        {
            warnings.Add($"{name}: a Fly Machine mounts one volume; only the first of its {volumes.Count} volumes is kept.");
        }

        var target = appCfg?.VolumeMountPath is { Length: > 0 } configured
            ? configured
            : volumes[0].TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(target))
        {
            warnings.Add($"{name}: its volume has no target path, so no volume is attached. Set Services.{name}.VolumeMountPath.");
            return null;
        }

        var volumeName = volumes[0].TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } vn
            ? FlyNames.Volume(vn)
            : "data";
        return new DesiredVolume(volumeName, target, Math.Max(appCfg?.VolumeSizeGB ?? 1, 1));
    }
}

/// <summary>Writes a <c>fly.toml</c> for an app, for deploying it with flyctl instead of Deployify.</summary>
public static class FlyToml
{
    public static string Write(DesiredApp app, GeneratedFly fly)
    {
        var s = new StringBuilder();
        s.AppendLine($"# Generated by Deployify for '{app.Resource}'. Deploy with: fly deploy --config {app.Name}.fly.toml");
        if (app.Secrets.Count > 0)
        {
            s.AppendLine($"# Set these secrets first (fly secrets set --app {app.Name}): {string.Join(", ", app.Secrets.Keys)}");
        }

        if (app.Copy is { } copy)
        {
            s.AppendLine($"# Push the image first: copy {copy.SourceRepository}:{copy.Tag} to {copy.TargetRepository}:{copy.Tag}");
        }

        s.AppendLine();
        s.AppendLine($"app = {Q(app.Name)}");
        s.AppendLine($"primary_region = {Q(app.Regions[0])}");
        s.AppendLine();
        s.AppendLine("[build]");
        s.AppendLine($"  image = {Q(app.Image)}");

        s.AppendLine();
        s.AppendLine("[deploy]");
        s.AppendLine($"  strategy = {Q(fly.Strategy switch { FlyUpdateStrategy.BlueGreen => "bluegreen", var x => x.ToString().ToLowerInvariant() })}");
        if (app.ReleaseCommand is not null)
        {
            s.AppendLine($"  release_command = {Q(string.Join(' ', app.ReleaseCommand))}");
        }

        if (app.Env.Count > 0)
        {
            s.AppendLine();
            s.AppendLine("[env]");
            foreach (var (key, value) in app.Env)
            {
                s.AppendLine($"  {key} = {Q(value)}");
            }
        }

        if (app.Entrypoint is not null || app.Cmd is not null)
        {
            s.AppendLine();
            s.AppendLine("[experimental]");
            if (app.Entrypoint is not null)
            {
                s.AppendLine($"  entrypoint = {Array(app.Entrypoint)}");
            }

            if (app.Cmd is not null)
            {
                s.AppendLine($"  cmd = {Array(app.Cmd)}");
            }
        }

        foreach (var port in app.Exposure == FlyExposure.None ? [] : app.Ports)
        {
            var http = app.HttpPorts.Contains(port);
            s.AppendLine();
            s.AppendLine("[[services]]");
            s.AppendLine("  protocol = \"tcp\"");
            s.AppendLine($"  internal_port = {port.ToString(CultureInfo.InvariantCulture)}");
            s.AppendLine($"  auto_stop_machines = {Q(app.AutoStop.ToString().ToLowerInvariant())}");
            s.AppendLine("  auto_start_machines = true");
            if (app.AutoStop != FlyAutoStop.Off && app.MinMachinesRunning is { } min)
            {
                s.AppendLine($"  min_machines_running = {min.ToString(CultureInfo.InvariantCulture)}");
            }

            if (app.Exposure == FlyExposure.Public && port == app.HttpPort)
            {
                s.AppendLine();
                s.AppendLine("  [[services.ports]]");
                s.AppendLine("    port = 80");
                s.AppendLine("    handlers = [\"http\"]");
                s.AppendLine("    force_https = true");
                s.AppendLine();
                s.AppendLine("  [[services.ports]]");
                s.AppendLine("    port = 443");
                s.AppendLine("    handlers = [\"tls\", \"http\"]");
            }

            if (port is not (80 or 443) || app.Exposure != FlyExposure.Public)
            {
                s.AppendLine();
                s.AppendLine("  [[services.ports]]");
                s.AppendLine($"    port = {port.ToString(CultureInfo.InvariantCulture)}");
                s.AppendLine($"    handlers = {(http ? "[\"http\"]" : "[]")}");
            }
        }

        if (app.HealthCheck is { } check)
        {
            s.AppendLine();
            s.AppendLine("[checks.http]");
            s.AppendLine("  type = \"http\"");
            s.AppendLine($"  port = {check.Port.ToString(CultureInfo.InvariantCulture)}");
            s.AppendLine("  method = \"GET\"");
            s.AppendLine($"  path = {Q(check.Path)}");
            if (check.Https)
            {
                s.AppendLine("  protocol = \"https\"");
                s.AppendLine("  tls_skip_verify = true");
            }

            s.AppendLine($"  interval = {Q(check.Interval)}");
            s.AppendLine($"  timeout = {Q(check.Timeout)}");
            s.AppendLine($"  grace_period = {Q(check.GracePeriod)}");
        }

        if (app.Volume is { } volume)
        {
            s.AppendLine();
            s.AppendLine("[[mounts]]");
            s.AppendLine($"  source = {Q(volume.Name)}");
            s.AppendLine($"  destination = {Q(volume.MountPath)}");
            s.AppendLine($"  initial_size = \"{volume.SizeGB.ToString(CultureInfo.InvariantCulture)}gb\"");
        }

        s.AppendLine();
        s.AppendLine("[[vm]]");
        s.AppendLine($"  cpu_kind = {Q(app.CpuKind)}");
        s.AppendLine($"  cpus = {app.Cpus.ToString(CultureInfo.InvariantCulture)}");
        s.AppendLine($"  memory_mb = {app.MemoryMb.ToString(CultureInfo.InvariantCulture)}");
        return s.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string Array(IEnumerable<string> values) => "[" + string.Join(", ", values.Select(Q)) + "]";

    /// <summary>A TOML basic string.</summary>
    private static string Q(string value)
    {
        var s = new StringBuilder("\"");
        foreach (var c in value)
        {
            s.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString()
            });
        }

        return s.Append('"').ToString();
    }
}

internal static partial class EnvKey
{
    public static bool IsValid(string key) => Pattern().IsMatch(key);

    [System.Text.RegularExpressions.GeneratedRegex("^[_A-Za-z][_A-Za-z0-9]*$")]
    private static partial System.Text.RegularExpressions.Regex Pattern();
}
