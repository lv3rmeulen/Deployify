using System;
using System.Collections.Generic;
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
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.CloudRun;

/// <summary>One Cloud Run service, derived from an Aspire resource.</summary>
public sealed class CloudRunService
{
    public string Name { get; set; } = string.Empty;
    public string? Image { get; set; }
    public string ImageTag { get; set; } = "latest";
    public int Port { get; set; }

    /// <summary>The Aspire binding is external: the service is public (ingress <c>all</c>).</summary>
    public bool External { get; set; }

    public int MinInstances { get; set; }
    public int MaxInstances { get; set; } = 3;
    public string Cpu { get; set; } = "1";
    public string Memory { get; set; } = "512Mi";
    public Dictionary<string, string> Env { get; set; } = [];

    /// <summary>Env vars whose value contains a secret parameter; each becomes a Secret Manager secret.</summary>
    public Dictionary<string, ResolvedValue> SecretEnv { get; set; } = [];

    /// <summary>The AppHost's probes Cloud Run can call, at most one of each type.</summary>
    public IReadOnlyList<HttpProbe> Probes { get; set; } = [];

    public List<string> Dependencies { get; set; } = [];
    public bool IsProject { get; set; }
    public RolloutStrategy Rollout { get; set; } = RolloutStrategy.Rolling;
}

/// <summary>
/// Generates a Cloud Run service spec (Knative <c>serving.knative.dev/v1</c> Service, as JSON)
/// per HTTP service: <c>{service}.service.json</c>, applied with <c>gcloud run services replace</c>.
/// Services reach each other at their <c>https://{name}-{projectNumber}.{region}.run.app</c>
/// address, where the name is the service's Cloud Run name (see <see cref="CloudRunNames"/>). Secret env
/// vars are Secret Manager references, never values.
/// </summary>
public sealed class CloudRunManifestGenerator(ILogger? logger = null)
{
    /// <summary>The longest Cloud Run lets a startup probe try: failureThreshold × periodSeconds.</summary>
    private const int MaxStartupSeconds = 600;

    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    public const string ManagedByLabel = "deployify-managed-by";
    public const string ManagedByValue = "deployify";
    public const string EnvironmentLabel = "deployify-env";
    public const string SpecLabel = "deployify-spec";
    public const string ServiceLabel = "deployify-service";

    /// <summary>
    /// Revision annotation that maps an alias to a secret in another project: <c>{alias}:projects/{number}/secrets/{name}</c>,
    /// comma-separated. A <c>secretKeyRef</c> names the alias.
    /// </summary>
    public const string SecretsAnnotation = "run.googleapis.com/secrets";

    /// <summary>Tag that makes a canary or blue-green candidate reachable at <c>https://candidate---{host}</c>.</summary>
    public const string CandidateTag = "candidate";

    /// <summary>Variables Cloud Run sets itself and refuses in a spec.</summary>
    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal) { "PORT", "K_SERVICE", "K_REVISION", "K_CONFIGURATION" };

    public static string SpecFileName(string service) => $"{service}.service.json";

    /// <summary>The host name Cloud Run gives a service: <c>{service}-{projectNumber}.{region}.run.app</c>.</summary>
    public static string Host(string service, string projectNumber, string region) => $"{service}-{projectNumber}.{region}.run.app";

    public async Task<IReadOnlyList<CloudRunService>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, CloudRunTargetConfig cfg, string? projectNumber,
        CancellationToken ct = default, string? job = null)
    {
        var ports = ServicePorts.Assign(manifest, cfg.BasePort);
        var resolver = new PlaceholderResolver(manifest, ports, new EndpointStrategy
        {
            Host = name => Host(CloudRunNames.Resource(cfg.ServicePrefix, name), projectNumber ?? throw MissingProjectNumber(name), cfg.Region),
            Port = (_, _, _) => 443,
            Url = (res, _, scheme, _) => scheme is "http" or "https"
                ? $"https://{Host(CloudRunNames.Resource(cfg.ServicePrefix, res), projectNumber ?? throw MissingProjectNumber(res), cfg.Region)}"
                : null
        }, ParameterResolution.For(config));

        var services = new List<CloudRunService>();
        var withoutHttp = new List<string>();
        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable || config.IgnoreResources.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            // A run-once job (a Cloud Run job, not a service) needs no HTTP port.
            var http = resource.HttpBinding;
            if (http is null && name != job)
            {
                withoutHttp.Add(name);
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            // WithReplicas is the least the service runs. Cloud Run still scales it up from there.
            var replicas = ResourceReplicas.Read(resource);
            var maxInstances = overrides?.Count ?? Math.Max(cfg.MaxInstances, replicas ?? 0);
            services.Add(new CloudRunService
            {
                Name = name,
                Image = ServiceImage.For(name, resource, config),
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Port = http is { } h ? ports[(name, h.Key)] : 0,
                External = http?.Value.IsExternal ?? false,
                MinInstances = replicas is { } least ? Math.Min(least, maxInstances) : cfg.MinInstances,
                MaxInstances = maxInstances,
                Cpu = cfg.Cpu,
                Memory = cfg.Memory,
                Env = env.Plain.Where(kv => !s_reserved.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                SecretEnv = env.Secrets,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? [],
                IsProject = resource.IsProject,
                Probes = http is { } main ? Probes(name, resource, label => ports[(name, label)], ports[(name, main.Key)]) : [],
                Rollout = RolloutStrategies.For(config, name)
            });
        }

        if (withoutHttp.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cloud Run runs HTTP services, and {string.Join(", ", withoutHttp)} {(withoutHttp.Count == 1 ? "has" : "have")} no HTTP binding. " +
                "Run them elsewhere (Memorystore, Cloud SQL, a VM), pass their address in as a parameter, and list them in ignoreResources.");
        }

        Unresolved = [.. resolver.Unresolved];
        foreach (var problem in Unreachable(services, cfg).Where(p => _warned.Add($"reach/{p.Caller}/{p.Callee}")))
        {
            logger?.LogWarning("{Problem}", problem.Message);
        }

        return services;
    }

    /// <summary>
    /// Services that call one with internal ingress (a reference to it, in the AppHost) without a way in. A call to a
    /// <c>*.run.app</c> address goes through the VPC only with VPC egress (a connector, or Direct VPC egress) set to
    /// <c>all-traffic</c>; otherwise it leaves over the internet, which internal ingress turns away.
    /// </summary>
    public static IReadOnlyList<(string Caller, string Callee, string Message)> Unreachable(
        IReadOnlyList<CloudRunService> services, CloudRunTargetConfig cfg)
    {
        if (string.Equals(cfg.InternalIngress, "all", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var throughVpc = (!string.IsNullOrWhiteSpace(cfg.VpcConnector) || !string.IsNullOrWhiteSpace(cfg.Network)) &&
                         string.Equals(cfg.VpcEgress, "all-traffic", StringComparison.OrdinalIgnoreCase);
        if (throughVpc)
        {
            return [];
        }

        var internalOnes = services.Where(s => !s.External).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var how = string.IsNullOrWhiteSpace(cfg.VpcConnector) && string.IsNullOrWhiteSpace(cfg.Network)
            ? "it has no VPC egress"
            : $"its vpcEgress is {cfg.VpcEgress}";
        return
        [
            .. services.SelectMany(caller => caller.Dependencies.Distinct(StringComparer.Ordinal)
                .Where(internalOnes.Contains)
                .Select(callee => (caller.Name, callee,
                    $"{caller.Name} calls {callee}, whose ingress is {cfg.InternalIngress}, and {how}, so its calls leave over the internet " +
                    "and Cloud Run turns them away. Set cloudrun.vpcConnector (or network and subnet) with vpcEgress all-traffic, " +
                    $"or set internalIngress to all, or mark {callee}'s endpoint external in the AppHost.")))
        ];
    }

    /// <summary>The AppHost's probes, without those Cloud Run can't call: it only calls the service's own port, over HTTP.</summary>
    private List<HttpProbe> Probes(string service, AspireResource resource, Func<string, int> port, int servicePort)
    {
        var all = HttpProbe.Read(service, resource, port);
        var usable = all.Where(p => p.Port == servicePort && !p.Https).ToList();
        foreach (var probe in all.Except(usable).Where(p => _warned.Add($"{service}/{p.Type}")))
        {
            logger?.LogWarning("The {Probe} of {Service} is left out: Cloud Run only calls the service's own port, without TLS.", probe, service);
        }

        if (usable.FirstOrDefault(p => p.Type == ResourceProbe.Startup) is { } startup && Period(startup) * (startup.Settings.FailureThreshold ?? 3) > MaxStartupSeconds)
        {
            throw new InvalidOperationException(
                $"The startup probe of '{service}' tries for {Period(startup) * (startup.Settings.FailureThreshold ?? 3)} seconds, and Cloud Run " +
                $"allows {MaxStartupSeconds} (failureThreshold × periodSeconds).");
        }

        return usable;
    }

    /// <summary>The probe's period, no shorter than its timeout: Cloud Run turns that down.</summary>
    private static int Period(HttpProbe probe)
        => Math.Max(probe.Settings.PeriodSeconds is >= 1 and var period ? period : 10, probe.Settings.TimeoutSeconds ?? 1);

    private static JsonObject ProbeSpec(HttpProbe probe)
    {
        var spec = new JsonObject
        {
            ["httpGet"] = new JsonObject { ["path"] = probe.Path, ["port"] = probe.Port },
            ["periodSeconds"] = Period(probe)
        };
        void Add(string name, int? value)
        {
            if (value >= 1)
            {
                spec[name] = value.Value;
            }
        }

        Add("timeoutSeconds", probe.Settings.TimeoutSeconds);
        Add("failureThreshold", probe.Settings.FailureThreshold);
        if (probe.Type == ResourceProbe.Readiness)
        {
            Add("successThreshold", probe.Settings.SuccessThreshold); // and it has no initial delay
        }
        else
        {
            Add("initialDelaySeconds", probe.Settings.InitialDelaySeconds);
        }

        return spec;
    }

    /// <summary>Placeholders from the last <see cref="GenerateAsync"/> that could not be resolved.</summary>
    public IReadOnlyList<string> Unresolved { get; private set; } = [];

    private static InvalidOperationException MissingProjectNumber(string service)
        => new($"Another service refers to {service}'s address, which contains the project number. " +
               "Set cloudrun.projectNumber, or make sure 'gcloud projects describe' works so Deployify can look it up.");

    /// <summary>Secret Manager secret holding env var <paramref name="key"/> of <paramref name="service"/>.</summary>
    public static string SecretName(string prefix, string service, string key)
    {
        var name = $"{prefix}-{service}-{key}";
        var clean = new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);
        return clean.Length > 255 ? clean[..255] : clean;
    }

    /// <summary>The alias a revision reads <paramref name="secret"/> in another project by: lowercase, from a hash of its name.</summary>
    public static string SecretAlias(string secret)
        => "secret-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)))[..12];

    /// <summary>
    /// Env vars that would share a Secret Manager secret, each as a message: <see cref="SecretName"/> turns characters a
    /// secret name can't hold into '-' and cuts long names, so <c>a-b</c>'s <c>C</c> and <c>a</c>'s <c>b-C</c> both
    /// become <c>{prefix}-a-b-C</c>. Each apply would overwrite the other's value.
    /// </summary>
    public static IReadOnlyList<string> SecretCollisions(IReadOnlyList<CloudRunService> services, string prefix)
        => [.. SecretCollisionsBy(services, prefix).Select(c => c.Message)];

    /// <summary><see cref="SecretCollisions"/>, with the services each one involves.</summary>
    public static IReadOnlyList<(IReadOnlyList<string> Services, string Message)> SecretCollisionsBy(
        IReadOnlyList<CloudRunService> services, string prefix)
        =>
        [
            .. services.SelectMany(s => s.SecretEnv.Keys.Select(key => (Service: s.Name, Key: key, Secret: SecretName(prefix, s.Name, key))))
                .GroupBy(v => v.Secret, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => ((IReadOnlyList<string>)[.. g.Select(v => v.Service).Distinct(StringComparer.Ordinal)],
                    $"{string.Join(" and ", g.Select(v => $"{v.Key} of {v.Service}"))} would share the Secret Manager secret {g.Key}, " +
                    "and each deploy would overwrite the other's value. Rename one of the env vars or services."))
        ];

    /// <summary>Label values: lowercase letters, digits, '-' and '_', at most 63 characters.</summary>
    public static string LabelValue(string value)
    {
        var clean = new string([.. value.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);
        return clean.Length > 63 ? clean[..63] : clean;
    }

    /// <summary>The service spec, with the spec hash label set (see <see cref="SpecLabel"/>).</summary>
    public static JsonObject BuildSpec(CloudRunService svc, CloudRunTargetConfig cfg, string secretPrefix)
    {
        var labels = new JsonObject { [ManagedByLabel] = ManagedByValue };
        if (cfg.DeployifyEnvironment is { Length: > 0 } environment)
        {
            labels[EnvironmentLabel] = LabelValue(environment);
        }

        var env = new JsonArray();
        foreach (var (key, value) in svc.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            env.Add(new JsonObject { ["name"] = key, ["value"] = value });
        }

        // Secrets in another project are reached through an alias the revision maps to their full name.
        var elsewhere = cfg.SecretProject is { Length: > 0 } secretProject && secretProject != cfg.ProjectId && svc.SecretEnv.Count > 0;
        var aliases = new List<string>();
        foreach (var key in svc.SecretEnv.Keys.Order(StringComparer.Ordinal))
        {
            var secret = SecretName(secretPrefix, svc.Name, key);
            var reference = secret;
            if (elsewhere)
            {
                var number = cfg.SecretProjectNumber ?? throw new InvalidOperationException(
                    $"{svc.Name} reads secrets from project {cfg.SecretProject}, and Cloud Run needs its number: set " +
                    "secrets.gcpSecretManager.projectNumber, or make sure 'gcloud projects describe' works so Deployify can look it up.");
                reference = SecretAlias(secret);
                aliases.Add($"{reference}:projects/{number}/secrets/{secret}");
            }

            env.Add(new JsonObject
            {
                ["name"] = key,
                ["valueFrom"] = new JsonObject
                {
                    ["secretKeyRef"] = new JsonObject { ["name"] = reference, ["key"] = "latest" }
                }
            });
        }

        var container = new JsonObject
        {
            ["image"] = ImageReference.Format(svc.Image!, svc.ImageTag),
            ["ports"] = new JsonArray(new JsonObject { ["name"] = "http1", ["containerPort"] = svc.Port }),
            ["resources"] = new JsonObject { ["limits"] = new JsonObject { ["cpu"] = svc.Cpu, ["memory"] = svc.Memory } }
        };
        if (env.Count > 0)
        {
            container["env"] = env;
        }

        foreach (var probe in svc.Probes)
        {
            container[$"{probe.Type}Probe"] = ProbeSpec(probe);
        }

        var templateAnnotations = new JsonObject
        {
            ["autoscaling.knative.dev/minScale"] = svc.MinInstances.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["autoscaling.knative.dev/maxScale"] = svc.MaxInstances.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (aliases.Count > 0)
        {
            templateAnnotations[SecretsAnnotation] = string.Join(',', aliases);
        }
        if (cfg.VpcConnector is { Length: > 0 } connector)
        {
            templateAnnotations["run.googleapis.com/vpc-access-connector"] = connector;
            templateAnnotations["run.googleapis.com/vpc-access-egress"] = cfg.VpcEgress;
        }
        else if (cfg.Network is { Length: > 0 } network)
        {
            var nic = new JsonObject { ["network"] = network };
            if (cfg.Subnet is { Length: > 0 } subnet)
            {
                nic["subnetwork"] = subnet;
            }

            templateAnnotations["run.googleapis.com/network-interfaces"] = new JsonArray(nic).ToJsonString();
            templateAnnotations["run.googleapis.com/vpc-access-egress"] = cfg.VpcEgress;
        }

        var podSpec = new JsonObject();
        if (cfg.ServiceAccount is { Length: > 0 } account)
        {
            podSpec["serviceAccountName"] = account;
        }

        if (cfg.Concurrency is { } concurrency)
        {
            podSpec["containerConcurrency"] = concurrency;
        }

        podSpec["containers"] = new JsonArray(container);

        var spec = new JsonObject
        {
            ["apiVersion"] = "serving.knative.dev/v1",
            ["kind"] = "Service",
            ["metadata"] = new JsonObject
            {
                ["name"] = CloudRunNames.Resource(cfg.ServicePrefix, svc.Name),
                ["labels"] = labels,
                ["annotations"] = new JsonObject { ["run.googleapis.com/ingress"] = svc.External ? "all" : cfg.InternalIngress }
            },
            ["spec"] = new JsonObject
            {
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["labels"] = labels.DeepClone(), ["annotations"] = templateAnnotations },
                    ["spec"] = podSpec
                },
                ["traffic"] = new JsonArray(new JsonObject { ["latestRevision"] = true, ["percent"] = 100 })
            }
        };

        // Only on the service, so the revision template (and the revisions it makes) doesn't change with it.
        spec["metadata"]!["labels"]![ServiceLabel] = LabelValue(svc.Name);
        spec["metadata"]!["labels"]![SpecLabel] = Hash(spec);
        return spec;
    }

    /// <summary>
    /// A Cloud Run job (<c>run.googleapis.com/v1</c> Job) for one run-once job: one task, no
    /// retries, that gives up after <paramref name="timeout"/>, with the container, network,
    /// service account and labels a service of that name would get, and its secrets pinned to
    /// <paramref name="secretVersions"/>. No port: a job serves nothing.
    /// </summary>
    public static JsonObject BuildJobSpec(
        CloudRunService svc, CloudRunTargetConfig cfg, string secretPrefix, IReadOnlyDictionary<string, string> secretVersions,
        TimeSpan timeout)
    {
        var service = ForDeploy(BuildSpec(svc, cfg, secretPrefix), secretVersions, stableRevision: null);
        var template = service["spec"]!["template"]!.AsObject();
        var podSpec = template["spec"]!.AsObject();
        var containers = podSpec["containers"]!.DeepClone().AsArray();
        foreach (var container in containers.OfType<JsonObject>())
        {
            container.Remove("ports");
        }

        var taskSpec = new JsonObject { ["containers"] = containers, ["maxRetries"] = 0, ["timeoutSeconds"] = (long)Math.Ceiling(timeout.TotalSeconds) };
        if (podSpec["serviceAccountName"] is { } account)
        {
            taskSpec["serviceAccountName"] = account.DeepClone();
        }

        // The network annotations go on the execution template; scaling ones don't apply to jobs.
        var annotations = new JsonObject();
        foreach (var (key, value) in template["metadata"]!["annotations"]!.AsObject())
        {
            if (!key.StartsWith("autoscaling.knative.dev/", StringComparison.Ordinal))
            {
                annotations[key] = value?.DeepClone();
            }
        }

        var labels = service["metadata"]!["labels"]!.DeepClone().AsObject();
        labels.Remove(SpecLabel);
        return new JsonObject
        {
            ["apiVersion"] = "run.googleapis.com/v1",
            ["kind"] = "Job",
            ["metadata"] = new JsonObject { ["name"] = CloudRunNames.Resource(cfg.ServicePrefix, svc.Name), ["labels"] = labels },
            ["spec"] = new JsonObject
            {
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["labels"] = labels.DeepClone(), ["annotations"] = annotations },
                    ["spec"] = new JsonObject
                    {
                        ["taskCount"] = 1,
                        ["parallelism"] = 1,
                        ["template"] = new JsonObject { ["spec"] = taskSpec }
                    }
                }
            }
        };
    }


    /// <summary>
    /// The settings Deployify sets on a service that differ between the generated <paramref name="spec"/> and the
    /// <paramref name="live"/> service: changed in the console or with gcloud, where the spec label stays as it was.
    /// Secret versions are left out (a deploy pins them), and so are settings the spec leaves to Cloud Run, which fills
    /// in its defaults.
    /// </summary>
    public static IReadOnlyList<string> LiveChanges(JsonObject spec, JsonObject live)
    {
        if (live["spec"]?["template"] is null)
        {
            return []; // nothing to compare with
        }

        var wanted = Settings(spec);
        var actual = Settings(live);
        return [.. wanted.Where(kv => !actual.TryGetValue(kv.Key, out var value) || value != kv.Value).Select(kv => kv.Key)];
    }

    private static Dictionary<string, string> Settings(JsonObject service)
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string name, JsonNode? value)
        {
            if (value is not null)
            {
                settings[name] = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
            }
        }

        Add("ingress", service["metadata"]?["annotations"]?["run.googleapis.com/ingress"]);
        var template = service["spec"]?["template"];
        foreach (var key in new[]
                 {
                     "autoscaling.knative.dev/minScale", "autoscaling.knative.dev/maxScale", "run.googleapis.com/vpc-access-connector",
                     "run.googleapis.com/vpc-access-egress", "run.googleapis.com/network-interfaces", SecretsAnnotation
                 })
        {
            Add(key[(key.IndexOf('/') + 1)..], template?["metadata"]?["annotations"]?[key]);
        }

        // Cloud Run leaves a minimum of 0 out, and may reformat the JSON of the network interfaces.
        settings.TryAdd("minScale", "0");
        if (settings.TryGetValue("network-interfaces", out var nics))
        {
            try
            {
                settings["network-interfaces"] = JsonNode.Parse(nics)?.ToJsonString() ?? nics;
            }
            catch (JsonException)
            {
                // Compared as written.
            }
        }

        Add("serviceAccount", template?["spec"]?["serviceAccountName"]);
        Add("concurrency", template?["spec"]?["containerConcurrency"]);
        if (template?["spec"]?["containers"]?[0] is JsonObject container)
        {
            Add("image", container["image"]);
            Add("cpu", container["resources"]?["limits"]?["cpu"]);
            if (settings.TryGetValue("cpu", out var cpu))
            {
                settings["cpu"] = Cores(cpu);
            }

            Add("memory", container["resources"]?["limits"]?["memory"]);
            settings["env"] = string.Join('\n', (container["env"]?.AsArray() ?? []).OfType<JsonObject>()
                .Select(e => e["valueFrom"]?["secretKeyRef"]?["name"] is { } secret
                    ? $"{(string?)e["name"]}=secret:{(string?)secret}"
                    : $"{(string?)e["name"]}={(string?)e["value"]}")
                .Order(StringComparer.Ordinal));
        }

        return settings;
    }

    /// <summary>A CPU amount in cores: <c>1000m</c> and <c>1</c> are the same.</summary>
    private static string Cores(string cpu)
        => cpu.EndsWith('m') && decimal.TryParse(cpu[..^1], System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var milli)
            ? (milli / 1000m).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
            : decimal.TryParse(cpu, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var cores)
                ? cores.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)
                : cpu;

    /// <summary>The file a run-once job's spec is written to.</summary>
    public static string JobSpecFileName(string job) => $"{job}.job.json";

    /// <summary>A short hash of the spec (without its own hash label), for plan and diff.</summary>
    internal static string Hash(JsonObject spec)
    {
        var copy = spec.DeepClone().AsObject();
        copy["metadata"]?["labels"]?.AsObject().Remove(SpecLabel);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToJsonString()));
        return Convert.ToHexStringLower(bytes)[..16];
    }

    private static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };

    public async Task<string> WriteSpecAsync(
        CloudRunService svc, EnvironmentConfig config, CloudRunTargetConfig cfg, string secretPrefix, string outputDirectory,
        CancellationToken ct = default)
    {
        if (svc.SecretEnv.Count > 0 && config.Secrets.Backend != SecretBackendType.GcpSecretManager)
        {
            throw new InvalidOperationException(
                $"{svc.Name} has secret values, and Cloud Run reads secrets from Secret Manager: set secrets.backend to GcpSecretManager.");
        }

        Directory.CreateDirectory(outputDirectory);
        var path = Path.Combine(outputDirectory, SpecFileName(svc.Name));
        await File.WriteAllTextAsync(path, BuildSpec(svc, cfg, secretPrefix).ToJsonString(s_write) + "\n", new UTF8Encoding(false), ct);
        if (svc.SecretEnv.Count > 0)
        {
            SecretLeakScanner.EnsureClean([path], SecretKeys.SecretValues(svc.SecretEnv.Values));
        }

        return path;
    }

    /// <summary>
    /// The spec as it is deployed: every secret reference pinned to the version just written, so
    /// a revision keeps its secrets (and going back to it brings back their old values), and for
    /// a canary or blue-green candidate the traffic left on <paramref name="stableRevision"/>, with
    /// the new revision tagged <see cref="CandidateTag"/>.
    /// </summary>
    public static JsonObject ForDeploy(JsonObject spec, IReadOnlyDictionary<string, string> secretVersions, string? stableRevision)
    {
        var copy = spec.DeepClone().AsObject();
        // A secret in another project is referenced by its alias: pin it by the name the alias stands for.
        var aliases = ((string?)copy["spec"]?["template"]?["metadata"]?["annotations"]?[SecretsAnnotation] ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(a => a.Split(':', 2))
            .Where(p => p.Length == 2)
            .ToDictionary(p => p[0], p => p[1][(p[1].LastIndexOf('/') + 1)..], StringComparer.Ordinal);
        var containers = copy["spec"]?["template"]?["spec"]?["containers"]?.AsArray() ?? [];
        foreach (var container in containers)
        {
            foreach (var env in container?["env"]?.AsArray() ?? [])
            {
                if (env?["valueFrom"]?["secretKeyRef"] is JsonObject reference &&
                    (string?)reference["name"] is { } name &&
                    secretVersions.TryGetValue(aliases.GetValueOrDefault(name, name), out var version))
                {
                    reference["key"] = version;
                }
            }
        }

        if (stableRevision is not null)
        {
            copy["spec"]!["traffic"] = new JsonArray(
                new JsonObject { ["revisionName"] = stableRevision, ["percent"] = 100 },
                new JsonObject { ["latestRevision"] = true, ["percent"] = 0, ["tag"] = CandidateTag });
        }

        return copy;
    }
}
