using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Generates Azure Container Apps JSON spec files from Aspire resources.
///
/// Output per service:
///   {outputDir}/{serviceName}.containerapp.json
///
/// The JSON matches the `az containerapp create --yaml` / ARM template shape
/// and can be applied directly via:
///   az containerapp create --resource-group rg --environment env \
///       --yaml {service}.containerapp.json
/// </summary>
public sealed class AcaManifestGenerator
{
    public async Task<IReadOnlyList<AcaApp>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        AcaTargetConfig acaConfig, CancellationToken ct = default)
        => await GenerateAsync(manifest, config, acaConfig, ct, AcaAzureState.None);

    internal async Task<IReadOnlyList<AcaApp>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig acaConfig, CancellationToken ct, AcaAzureState azure)
    {
        var apps = new List<AcaApp>();
        var ports = ServicePorts.Assign(manifest, acaConfig.BasePort);
        var resolver = Resolver(manifest, config, acaConfig, azure);


        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            // As in Aspire, WithReplicas is the least the app runs. Container Apps still scales it up from there.
            var replicas = ResourceReplicas.Read(resource);
            var maxReplicas = overrides?.Count ?? Math.Max(acaConfig.MaxReplicas, replicas ?? 0);

            var app = new AcaApp
            {
                Name = name,
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                MinReplicas = replicas is { } least ? Math.Min(least, maxReplicas) : acaConfig.MinReplicas,
                MaxReplicas = maxReplicas,
                Cpu = acaConfig.DefaultCpu,
                Memory = acaConfig.DefaultMemory,
                IsProjectService = resource.IsProject,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? [],
                IngressType = acaConfig.IngressType,
                Rollout = RolloutStrategies.For(config, name)
            };

            // The dashboard keeps telemetry in memory: with no replica, or two, part of it is lost. And telemetry doesn't
            // wake it. aca.services and the count override still go before this.
            if (config.DeployDashboard && name == AspireDashboard.ResourceName && overrides?.Count is null)
            {
                app.MinReplicas = app.MaxReplicas = 1;
            }

            app.Image = ServiceImage.For(name, resource, config);

            // Values that contain a secret parameter are kept apart and stored the target's own way.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            app.Env = env.Plain;
            app.SecretEnv = env.Secrets;

            await ApplyCommandAsync(app, resource, resolver, ct);

            if (resource.Bindings is not null)
            {
                var ingress = IngressBinding(resource, acaConfig.IngressType);
                foreach (var (label, binding) in resource.Bindings)
                {
                    app.Ports.Add(new AcaPort
                    {
                        Name = label,
                        ContainerPort = ports[(name, label)],
                        Protocol = binding.IsHttp ? "http" : binding.Protocol?.ToLowerInvariant() ?? "tcp",
                        IsHttp = binding.IsHttp,
                        IsExternal = binding.IsExternal,
                        Scheme = binding.Scheme?.ToLowerInvariant(),
                        Transport = binding.Transport?.ToLowerInvariant(),
                        IsIngress = label == ingress
                    });
                }
            }

            app.Volumes = [.. AcaVolumes.Read(name, resource)];
            app.HasBindMounts = AcaVolumes.HasBindMounts(resource);

            await ApplySettingsAsync(app, resource, overrides, acaConfig, resolver, ct);

            (app.Probes, var probeProblem) = AcaProbes.For(name, resource, acaConfig, label => ports[(name, label)]);
            app.SettingsProblem ??= probeProblem;
            ApplyAzure(app, resource, manifest, azure);

            // Only HTTP traffic wakes a Container App that has scaled to zero. An app without HTTP
            // ingress (a worker, or a database behind TCP ingress) would scale to zero and never start
            // again, so it keeps a replica running, unless a scale rule of its own (a queue) can wake it.
            if (app.MinReplicas < 1 && app.MaxReplicas > 0 && !HasHttpIngress(app) && app.Settings?.HasScaleRules != true)
            {
                app.MinReplicas = 1;
            }

            // Dapr
            if (resource.HasDaprSidecar)
            {
                app.DaprEnabled = true;
                // App IDs are unique per Container Apps environment, so they take the prefix too.
                app.DaprAppId = AcaNames.App(acaConfig.AppPrefix, resource.DaprAppId ?? name);
                (app.DaprAppPort, app.DaprAppProtocol) = DaprEndpoint.For(resource, label => ports[(name, label)]);
                if (app.DaprAppProtocol is not (null or "grpc"))
                {
                    app.DaprProblem =
                        $"'{name}' sets the Dapr app protocol '{app.DaprAppProtocol}', but Container Apps' sidecars only speak http and grpc " +
                        "to an app, without TLS. Set AppProtocol to one of those in the AppHost.";
                }
            }

            apps.Add(app);
        }

        foreach (var shared in apps.SelectMany(a => a.CustomDomains.Select(d => (App: a, d.Name))).GroupBy(d => d.Name).Where(g => g.Count() > 1))
        {
            shared.Last().App.SettingsProblem ??=
                $"The custom domain '{shared.Key}' is on {string.Join(" and ", shared.Select(d => d.App.Name))}; a domain leads to one app.";
        }

        var daprAppIds = apps.Where(a => a.DaprEnabled).Select(a => a.DaprAppId!).Order(StringComparer.Ordinal).ToList();
        foreach (var app in apps.Where(a => a.DaprEnabled))
        {
            app.DaprAppIds = daprAppIds;
        }

        Unresolved = [.. resolver.Unresolved];
        return apps;
    }

    /// <summary>Resolves the manifest's placeholders as the apps see each other and the AppHost's Azure resources.</summary>
    internal static PlaceholderResolver Resolver(AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig acaConfig, AcaAzureState azure)
    {
        var ports = ServicePorts.Assign(manifest, acaConfig.BasePort);

        // Apps in one environment reach each other's HTTP ingress at http://<app-name>;
        // the ingress listens on 80 and forwards to the target port. With an appPrefix the app
        // name isn't the service's, so references follow it to this environment's own app.
        // The binding the ingress serves is reached on port 80; another HTTP binding (a management or
        // metrics endpoint) is an additional port, reached on its own port.
        bool ViaIngress(string res, string binding)
        {
            var b = manifest.Resources[res].Bindings![binding];
            return b.IsHttp && (IngressBinding(manifest.Resources[res], acaConfig.IngressType) is not { } ingress ||
                                ingress == binding || ServedByIngress(b, manifest.Resources[res].Bindings![ingress],
                                    ports[(res, binding)], ports[(res, ingress)]));
        }

        // An app that only takes HTTPS is called at its full address (see AcaPublicAddress), if the binding is one its ingress serves.
        string? Infix(string res, string binding) => ViaIngress(res, binding) ? AcaPublicAddress.Infix(manifest, res, acaConfig) : null;

        string? FullHost(string res, string binding)
            => Infix(res, binding) is not { } infix ? null
                : azure.Domain is { Length: > 0 } domain ? AcaNames.App(acaConfig.AppPrefix, res) + infix + domain
                : throw new ExpressionException(ExpressionDiagnosticKind.MissingValue,
                    $"The address of '{res}' ends with the domain of the Container Apps environment, which isn't known yet; apply fills it in.");

        return new PlaceholderResolver(manifest, ports, new EndpointStrategy
        {
            Host = res => AcaNames.App(acaConfig.AppPrefix, res),
            BindingHost = FullHost,
            Scheme = (res, binding) => Infix(res, binding) is null ? null : "https",
            Port = (res, binding, containerPort) => !ViaIngress(res, binding) ? containerPort
                : Infix(res, binding) is null ? 80 : 443,
            Url = (res, binding, scheme, containerPort) => scheme is "http" or "https"
                ? FullHost(res, binding) is { } host
                    ? $"https://{host}"
                    : ViaIngress(res, binding)
                        ? $"http://{AcaNames.App(acaConfig.AppPrefix, res)}"
                        : $"http://{AcaNames.App(acaConfig.AppPrefix, res)}:{containerPort}"
                : null
        }, ParameterResolution.For(config), azure.Handlers);
    }

    /// <summary>
    /// The service's own settings: the AppHost's (<c>WithDeployifyContainerApp</c>, and below those Aspire's own <c>PublishAsAzureContainerApp</c>), with the environment's
    /// (<c>aca.services</c>) over them. The replica override (<c>count</c>) belongs to the environment too, so it
    /// wins over the AppHost's maximum.
    /// </summary>
    private static async Task ApplySettingsAsync(
        AcaApp app, AspireResource resource, ServiceOverride? overrides, AcaTargetConfig acaConfig, PlaceholderResolver resolver, CancellationToken ct)
    {
        var environment = acaConfig.Services?.GetValueOrDefault(app.Name);
        var appHost = AcaServiceSettings.FromManifest(resource);
        if (appHost is { MinReplicas: { } least, MaxReplicas: null } && least > acaConfig.MaxReplicas && AcaServiceSettings.FromAspire(resource)?.MinReplicas == least)
        {
            appHost.MaxReplicas = least; // as with WithReplicas, the environment's default doesn't take replicas away
        }

        if (AcaServiceSettings.Combine(appHost, environment) is not { } settings)
        {
            return;
        }

        app.Settings = settings;
        app.SettingsProblem = settings.Problem(app);
        await settings.ResolveAsync(async text =>
        {
            var value = await resolver.Expressions.ResolveAsync(text, ct);
            if (value.IsSecret)
            {
                app.SettingsProblem ??= $"The Container App settings of '{app.Name}' hold the secret {text}, which anyone who can read the app " +
                                        "could read. Give it to the service as an environment variable, which is kept as a secret.";
            }

            return value.ToString();
        });

        // ingressType None: this environment gives no app ingress, so no domain either, whatever the AppHost asks for.
        app.CustomDomains = app.IngressType == AcaIngressType.None
            ? []
            : [.. (settings.CustomDomains ?? []).Select(d => d.Normalized()).Where(d => d.Name.Length > 0).DistinctBy(d => d.Name)];
        app.SettingsProblem ??= settings.DomainProblem(app);

        app.Cpu = settings.Cpu ?? app.Cpu;
        app.Memory = settings.Memory ?? app.Memory;
        app.MinReplicas = settings.MinReplicas ?? app.MinReplicas;
        app.MaxReplicas = overrides?.Count is null || environment?.MaxReplicas is not null ? settings.MaxReplicas ?? app.MaxReplicas : app.MaxReplicas;
        if (app.MinReplicas > app.MaxReplicas)
        {
            if (environment?.MinReplicas is not null)
            {
                app.SettingsProblem ??= $"aca.services.{app.Name} asks for at least {app.MinReplicas} replicas, but at most {app.MaxReplicas}.";
            }

            app.MinReplicas = app.MaxReplicas;
        }
    }

    /// <summary>
    /// For an app that uses Azure resources of the AppHost: the identity that has access to them, which Azure's client
    /// libraries find by these env vars, and its Key Vault secrets, which Container Apps reads itself.
    /// </summary>
    private static void ApplyAzure(AcaApp app, AspireResource resource, AspireManifest manifest, AcaAzureState azure)
    {
        if (azure.IdentityFor(resource, manifest) is { } identity)
        {
            app.AzureIdentityId = identity.Id;
            foreach (var (name, value) in new[] { ("AZURE_CLIENT_ID", identity.ClientId), ("AZURE_TOKEN_CREDENTIALS", "ManagedIdentityCredential") })
            {
                if (!app.SecretEnv.ContainsKey(name))
                {
                    app.Env.TryAdd(name, value);
                }
            }
        }

        foreach (var (name, value) in app.SecretEnv.Where(e => e.Value.Parts.Any(p => p is KeyVaultSecretPart)).ToList())
        {
            app.SecretEnv.Remove(name);
            if (value.Parts is [KeyVaultSecretPart secret])
            {
                app.KeyVaultEnv[name] = secret.Url;
            }
            else
            {
                app.SettingsProblem ??= $"'{app.Name}' puts a Key Vault secret inside a longer text in {name}, and Container Apps can only hand over " +
                                        "the secret itself. Give it to the service as an environment variable of its own.";
            }
        }
    }

    /// <summary>Env var that holds argument <paramref name="index"/> of an app's args when it holds a secret.</summary>
    public static string SecretArgVariable(int index)
        => $"DEPLOYIFY_ARG_{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The container's command (the AppHost's entrypoint) and args, which replace the image's
    /// <c>ENTRYPOINT</c> and <c>CMD</c> as they do under Docker. An argument that holds a secret goes into
    /// an env var of its own, kept like the other secrets, and the argument becomes
    /// <c>$(DEPLOYIFY_ARG_n)</c>, which Container Apps fills in when the container starts: an app's args
    /// can be read by anyone who can read the app.
    /// </summary>
    private static async Task ApplyCommandAsync(
        AcaApp app, AspireResource resource, PlaceholderResolver resolver, CancellationToken ct)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return;
        }

        if (ext.TryGetValue("entrypoint", out var entrypoint) && entrypoint.ValueKind == JsonValueKind.String &&
            entrypoint.GetString() is { Length: > 0 } command)
        {
            app.Command = [EscapeReferences(command)];
        }

        if (!ext.TryGetValue("args", out var args) || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() == 0)
        {
            return;
        }

        app.Args = [];
        foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String))
        {
            var value = await resolver.Expressions.ResolveAsync(arg.GetString()!, ct);
            if (!value.IsSecret)
            {
                app.Args.Add(EscapeReferences(value.ToString()));
                continue;
            }

            var variable = SecretArgVariable(app.Args.Count);
            while (app.Env.ContainsKey(variable) || app.SecretEnv.ContainsKey(variable))
            {
                variable += "_";
            }

            app.SecretEnv[variable] = value;
            app.Args.Add($"$({variable})");
        }
    }

    /// <summary>
    /// Container Apps reads <c>$(NAME)</c> in an env value, command or argument as an env var and <c>$$</c> as <c>$</c>,
    /// as Kubernetes does, so those are doubled to reach the container as written. A single <c>$</c>
    /// before anything else (a shell's <c>$NAME</c>) means nothing to it and stays as it is.
    /// </summary>
    internal static string EscapeReferences(string text)
        => System.Text.RegularExpressions.Regex.Replace(text, @"\${2,}|\$(?=\()", m => m.Value + m.Value);

    /// <summary>Whether the app gets ingress at all: HTTP, or else TCP.</summary>
    public static bool HasIngress(AcaApp app) => HasHttpIngress(app) || TcpPorts(app).Count > 0;

    /// <summary>Whether the app gets HTTP ingress: an HTTP binding, and ingress not turned off.</summary>
    public static bool HasHttpIngress(AcaApp app)
        => app.IngressType != AcaIngressType.None && app.Ports.Any(p => p.IsHttp);

    /// <summary>
    /// The HTTP binding the app's ingress serves. Ingress terminates TLS, so a plain <c>http</c> binding comes
    /// before <c>https</c> (Aspire gives a project both, and the container serves plain HTTP); with ingress
    /// <c>External</c>, a binding Aspire marked external comes before an internal one. Null without HTTP bindings.
    /// </summary>
    public static string? IngressBinding(AspireResource resource, AcaIngressType ingressType)
    {
        var http = resource.Bindings?.Where(b => b.Value.IsHttp).ToList() ?? [];
        if (http.Count == 0)
        {
            return null;
        }

        var plain = http.Where(b => !string.Equals(b.Value.Scheme, "https", StringComparison.OrdinalIgnoreCase)).ToList();
        var candidates = plain.Count > 0 ? plain : http;
        return (ingressType == AcaIngressType.External ? candidates.FirstOrDefault(b => b.Value.IsExternal).Key : null)
               ?? candidates[0].Key;
    }

    /// <summary>
    /// An HTTP binding the ingress already covers: an <c>https</c> binding next to a plain one (ingress
    /// terminates TLS), or one on the ingress binding's own port.
    /// </summary>
    private static bool ServedByIngress(AspireBinding binding, AspireBinding ingress, int port, int ingressPort)
        => port == ingressPort ||
           (string.Equals(binding.Scheme, "https", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ingress.Scheme, "https", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The ports next to the ingress binding's: the other HTTP bindings (a management or metrics endpoint)
    /// and the TCP ones, each once. An <c>https</c> binding next to a plain one isn't among them, nor is a
    /// binding on the ingress port.
    /// </summary>
    public static IReadOnlyList<AcaPort> AdditionalPorts(AcaApp app)
    {
        if (app.Ports.FirstOrDefault(p => p.IsIngress) is not { } ingress || app.IngressType == AcaIngressType.None)
        {
            return [];
        }

        var ingressHttps = string.Equals(ingress.Scheme, "https", StringComparison.OrdinalIgnoreCase);
        var http = app.Ports.Where(p => p.IsHttp && !p.IsIngress &&
                                        (ingressHttps || !string.Equals(p.Scheme, "https", StringComparison.OrdinalIgnoreCase)));
        return [.. http.Concat(TcpPorts(app))
            .Where(p => p.ContainerPort != ingress.ContainerPort)
            .DistinctBy(p => p.ContainerPort)];
    }

    /// <summary>
    /// The TCP bindings Container Apps can expose: every binding that isn't HTTP, except UDP, which
    /// Container Apps doesn't carry.
    /// </summary>
    public static IReadOnlyList<AcaPort> TcpPorts(AcaApp app)
        => app.IngressType == AcaIngressType.None
            ? []
            : [.. app.Ports.Where(p => !p.IsHttp && !string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase))];

    /// <summary>Placeholders from the last <see cref="Generate"/> call that could not be resolved.</summary>
    public IReadOnlyList<string> Unresolved { get; private set; } = [];

    public async Task<string> WriteAppSpecAsync(
        AcaApp app,
        EnvironmentConfig config,
        AcaTargetConfig acaConfig,
        string outputDirectory,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);

        var keyVault = config.Secrets.Backend == SecretBackendType.KeyVault ? config.Secrets.KeyVault : null;
        var json = SpecJson(app, config, acaConfig);

        var path = Path.Combine(outputDirectory, $"{app.Name}.containerapp.json");
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), ct);
        if (app.SecretEnv.Count > 0 && keyVault is null && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        if (config.Secrets.IsExternal && app.SecretEnv.Count > 0)
        {
            SecretLeakScanner.EnsureClean([path], SecretKeys.SecretValues(app.SecretEnv.Values));
        }

        app.SpecFilePath = path;
        return path;
    }

    /// <summary>The app spec <see cref="WriteAppSpecAsync"/> writes, as JSON text.</summary>
    public string SpecJson(AcaApp app, EnvironmentConfig config, AcaTargetConfig acaConfig)
    {
        var keyVault = config.Secrets.Backend == SecretBackendType.KeyVault ? config.Secrets.KeyVault : null;
        return ToJson(BuildAppSpec(app, acaConfig, keyVault), spec => app.Settings?.ApplyTo(spec, app));
    }

    /// <summary>
    /// Writes <c>{outputDirectory}/{job}.containerappjob.json</c>: a Container Apps job
    /// (<c>Microsoft.App/jobs</c>) started by hand, or at the times of <paramref name="schedule"/>; one replica, no retries, that gives up after
    /// <paramref name="timeout"/>. Its container, secrets, registry and identity are what the app
    /// of that name would get; it has no ingress, scale rules or Dapr.
    /// </summary>
    public async Task<string> WriteJobSpecAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig acaConfig, string outputDirectory, TimeSpan timeout,
        CancellationToken ct = default, string? schedule = null)
    {
        Directory.CreateDirectory(outputDirectory);
        var keyVault = config.Secrets.Backend == SecretBackendType.KeyVault ? config.Secrets.KeyVault : null;
        var appSpec = (Dictionary<string, object?>)BuildAppSpec(app, acaConfig, keyVault);
        var appProperties = (Dictionary<string, object?>)appSpec["properties"]!;
        var appConfiguration = (Dictionary<string, object?>)appProperties["configuration"]!;
        var appTemplate = (Dictionary<string, object>)appProperties["template"]!;

        var configuration = new Dictionary<string, object?>
        {
            ["triggerType"] = schedule is null ? "Manual" : "Schedule",
            ["replicaTimeout"] = (int)Math.Ceiling(timeout.TotalSeconds),
            ["replicaRetryLimit"] = 0
        };
        var trigger = new Dictionary<string, object> { ["parallelism"] = 1, ["replicaCompletionCount"] = 1 };
        if (schedule is not null)
        {
            trigger["cronExpression"] = schedule;
        }

        configuration[schedule is null ? "manualTriggerConfig" : "scheduleTriggerConfig"] = trigger;
        foreach (var key in new[] { "secrets", "registries" })
        {
            if (appConfiguration.TryGetValue(key, out var value))
            {
                configuration[key] = value;
            }
        }

        var properties = new Dictionary<string, object?>
        {
            ["configuration"] = configuration,
            ["template"] = appTemplate.TryGetValue("volumes", out var jobVolumes)
                ? new Dictionary<string, object> { ["containers"] = appTemplate["containers"], ["volumes"] = jobVolumes }
                : new Dictionary<string, object> { ["containers"] = appTemplate["containers"] }
        };
        if (appProperties.TryGetValue("environmentId", out var environmentId))
        {
            properties["environmentId"] = environmentId;
        }

        var spec = new Dictionary<string, object?>
        {
            ["location"] = acaConfig.Location,
            ["name"] = AcaNames.App(acaConfig.AppPrefix, app.Name),
            ["type"] = "Microsoft.App/jobs",
            ["properties"] = properties
        };
        if (appSpec.TryGetValue("identity", out var identity))
        {
            spec["identity"] = identity;
        }

        var json = ToJson(spec, job =>
        {
            app.Settings?.ApplyToJob(job);
            // A job runs to its end; a probe would only stop one that is busy, or that doesn't listen on a port.
            (job["properties"]!["template"]!["containers"]![0] as System.Text.Json.Nodes.JsonObject)!.Remove("probes");
        });
        var path = Path.Combine(outputDirectory, $"{app.Name}.containerappjob.json");
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), ct);
        if (app.SecretEnv.Count > 0 && keyVault is null && !OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        if (config.Secrets.IsExternal && app.SecretEnv.Count > 0)
        {
            SecretLeakScanner.EnsureClean([path], SecretKeys.SecretValues(app.SecretEnv.Values));
        }

        return path;
    }

    // ── Spec builder ──────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions s_spec = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>A generated spec as JSON text, with the service's own settings laid over it.</summary>
    private static string ToJson(object spec, Action<System.Text.Json.Nodes.JsonObject> settings)
    {
        var node = JsonSerializer.SerializeToNode(spec, s_spec)!.AsObject();
        settings(node);
        return node.ToJsonString(s_spec);
    }

    private static object BuildAppSpec(AcaApp app, AcaTargetConfig acaConfig, KeyVaultConfig? keyVault)
    {
        var imageRef = ImageReference.Format(app.Image!, app.ImageTag);

        var container = new Dictionary<string, object?>
        {
            ["name"] = app.Name,
            ["image"] = imageRef,
            ["resources"] = new Dictionary<string, object>
            {
                ["cpu"] = app.Cpu,
                ["memory"] = app.Memory
            }
        };

        if (app.Command is { Count: > 0 })
        {
            container["command"] = app.Command;
        }

        if (app.Args is { Count: > 0 })
        {
            container["args"] = app.Args;
        }

        var secretNames = SecretNames(app);
        if (app.Env.Count > 0 || app.SecretEnv.Count > 0 || app.KeyVaultEnv.Count > 0)
        {
            // Plain values are escaped; a secret's value isn't, since Container Apps doesn't expand what a secretRef holds.
            container["env"] = app.Env
                .Select(kvp => new Dictionary<string, string>
                {
                    ["name"] = kvp.Key,
                    ["value"] = EscapeReferences(kvp.Value)
                })
                .Concat(app.SecretEnv.Keys.Concat(app.KeyVaultEnv.Keys).Select(key => new Dictionary<string, string>
                {
                    ["name"] = key,
                    ["secretRef"] = secretNames[key]
                }))
                .ToList();
        }

        if (app.Probes.Count > 0)
        {
            container["probes"] = app.Probes.Select(p => p.ToSpec()).ToArray();
        }

        var volumes = VolumesSpec(app, acaConfig);
        if (volumes is not null)
        {
            container["volumeMounts"] = app.Volumes
                .Select(v => new Dictionary<string, object> { ["volumeName"] = v.Name, ["mountPath"] = v.Target })
                .ToArray();
        }

        var template = new Dictionary<string, object>
        {
            ["containers"] = new[] { container },
            ["scale"] = new Dictionary<string, object>
            {
                ["minReplicas"] = app.MinReplicas,
                ["maxReplicas"] = app.MaxReplicas
            }
        };

        if (volumes is not null)
        {
            template["volumes"] = volumes;
        }

        var properties = new Dictionary<string, object?>
        {
            ["configuration"] = BuildConfiguration(app, acaConfig, keyVault),
            ["template"] = template
        };
        // Without a subscription ID the environment ID would be malformed. Generate, validate, plan
        // and apply fill SubscriptionId from `az account show` when it isn't configured.
        if (!string.IsNullOrWhiteSpace(acaConfig.SubscriptionId))
        {
            properties["environmentId"] =
                $"/subscriptions/{acaConfig.SubscriptionId}/resourceGroups/{acaConfig.ResourceGroup}/providers/Microsoft.App/managedEnvironments/{acaConfig.EnvironmentName}";
        }

        var spec = new Dictionary<string, object?>
        {
            ["location"] = acaConfig.Location,
            ["name"] = AcaNames.App(acaConfig.AppPrefix, app.Name),
            ["type"] = "Microsoft.App/containerApps",
            ["properties"] = properties
        };

        if (BuildIdentity(app, acaConfig, keyVault) is { } identity)
        {
            spec["identity"] = identity;
        }

        return spec;
    }

    /// <summary>
    /// The registry entry and Key Vault secret references each name an identity, so the app
    /// must actually have them: every user-assigned identity they name, plus the system one
    /// when either uses "system".
    /// </summary>
    private static Dictionary<string, object>? BuildIdentity(AcaApp app, AcaTargetConfig acaConfig, KeyVaultConfig? keyVault)
    {
        var userAssigned = new List<string>();
        var system = false;

        void Use(string? identityResourceId)
        {
            if (identityResourceId is null)
            {
                system = true;
            }
            else if (!userAssigned.Contains(identityResourceId, StringComparer.OrdinalIgnoreCase))
            {
                userAssigned.Add(identityResourceId);
            }
        }

        if (acaConfig.AcrLoginServer is not null)
        {
            Use(acaConfig.AcrIdentityResourceId);
        }

        if (keyVault is not null && app.SecretEnv.Count > 0)
        {
            Use(keyVault.IdentityResourceId);
        }

        if (app.AzureIdentityId is not null)
        {
            Use(app.AzureIdentityId);
        }

        if (!system && userAssigned.Count == 0)
        {
            return null;
        }

        var identity = new Dictionary<string, object>
        {
            ["type"] = (system, userAssigned.Count > 0) switch
            {
                (true, true) => "SystemAssigned,UserAssigned",
                (true, false) => "SystemAssigned",
                _ => "UserAssigned"
            }
        };
        if (userAssigned.Count > 0)
        {
            identity["userAssignedIdentities"] = userAssigned.ToDictionary(id => id, _ => (object)new Dictionary<string, object>());
        }

        return identity;
    }

    /// <summary>
    /// Container Apps secret names for each secret env var. Secret names may only contain
    /// lowercase letters, digits, '-' and '.', so <c>ConnectionStrings__db</c> becomes
    /// <c>connectionstrings--db</c>; collisions get a numeric suffix.
    /// </summary>
    public static Dictionary<string, string> SecretNames(AcaApp app)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in app.SecretEnv.Keys.Concat(app.KeyVaultEnv.Keys).Order(StringComparer.Ordinal))
        {
            var name = new string([.. key.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '-')])
                .Trim('-', '.');
            if (name.Length == 0)
            {
                name = "secret";
            }

            if (name.Length > 240)
            {
                name = name[..240].TrimEnd('-', '.');
            }

            var candidate = name;
            for (var i = 2; !used.Add(candidate); i++)
            {
                candidate = $"{name}-{i}";
            }

            result[key] = candidate;
        }

        return result;
    }

    /// <summary>
    /// The template's <c>volumes</c>: an Azure Files share or an <c>EmptyDir</c> per volume, as
    /// <see cref="AcaTargetConfig.Volumes"/> says; null without volumes, or when they're refused.
    /// </summary>
    private static Dictionary<string, object>[]? VolumesSpec(AcaApp app, AcaTargetConfig acaConfig)
        => app.Volumes.Count == 0 || acaConfig.Volumes == AcaVolumeMode.Refuse
            ? null
            : [.. app.Volumes.Select(v => acaConfig.Volumes == AcaVolumeMode.AzureFiles
                ? new Dictionary<string, object>
                {
                    ["name"] = v.Name, ["storageType"] = "AzureFile", ["storageName"] = AcaVolumes.StorageName(acaConfig, v)
                }
                : new Dictionary<string, object> { ["name"] = v.Name, ["storageType"] = "EmptyDir" })];

    /// <summary>
    /// Why the apps can't be deployed as configured, or null: volumes while
    /// <see cref="AcaTargetConfig.Volumes"/> refuses them.
    /// </summary>
    public static string? VolumeProblem(IEnumerable<AcaApp> apps, AcaTargetConfig acaConfig)
    {
        var withVolumes = apps.Where(a => a.Volumes.Count > 0).Select(a => a.Name).ToList();
        if (withVolumes.Count == 0)
        {
            return null;
        }

        var services = string.Join(", ", withVolumes);
        return acaConfig.Volumes switch
        {
            AcaVolumeMode.Refuse =>
                $"{services} {(withVolumes.Count == 1 ? "has" : "have")} volumes, and a Container App keeps nothing on its own disk: " +
                "their data would be lost with every new revision or restart. Set aca.volumes to \"AzureFiles\" " +
                "to keep it on Azure Files shares, or to \"Ephemeral\" if losing it is fine. A database is better off as an " +
                "Azure managed database.",
            _ => null
        };
    }

    private static Dictionary<string, object> PortMapping(AcaPort port) => new()
    {
        ["external"] = false,
        ["targetPort"] = port.ContainerPort,
        ["exposedPort"] = port.ContainerPort
    };

    private static Dictionary<string, object?> BuildConfiguration(AcaApp app, AcaTargetConfig acaConfig, KeyVaultConfig? keyVault)
    {
        var config = new Dictionary<string, object?>();

        // Secret env values are declared as app secrets and referenced with secretRef. With
        // Key Vault, each app secret is a reference that Container Apps resolves with the
        // managed identity; the spec only holds the secret's URL.
        if (app.SecretEnv.Count > 0)
        {
            var names = SecretNames(app);
            config["secrets"] = app.SecretEnv
                .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
                .Select(kvp => keyVault is null
                    ? new Dictionary<string, string>
                    {
                        ["name"] = names[kvp.Key],
                        ["value"] = kvp.Value.ToString()
                    }
                    : new Dictionary<string, string>
                    {
                        ["name"] = names[kvp.Key],
                        ["keyVaultUrl"] = KeyVaultSecrets.SecretUrl(keyVault,
                            AcaKeyVault.AppSecretName(keyVault, acaConfig, app.Name, names[kvp.Key])),
                        ["identity"] = keyVault.IdentityResourceId ?? "system"
                    })
                .ToList();
        }

        if (app.KeyVaultEnv.Count > 0)
        {
            var names = SecretNames(app);
            var references = app.KeyVaultEnv.OrderBy(kvp => kvp.Key, StringComparer.Ordinal).Select(kvp => new Dictionary<string, string>
            {
                ["name"] = names[kvp.Key], ["keyVaultUrl"] = kvp.Value, ["identity"] = app.AzureIdentityId ?? "system"
            });
            config["secrets"] = config.TryGetValue("secrets", out var own) ? [.. (IEnumerable<Dictionary<string, string>>)own!, .. references] : references.ToList();
        }

        // Ingress: public only when Aspire marked the binding external; other HTTP services
        // get internal ingress so peers in the environment can still call them.
        var httpPort = app.Ports.FirstOrDefault(p => p.IsIngress);
        if (app.IngressType != AcaIngressType.None && httpPort is not null)
        {
            var ingress = new Dictionary<string, object>
            {
                ["external"] = app.IngressType == AcaIngressType.External && httpPort.IsExternal,
                ["targetPort"] = httpPort.ContainerPort,
                // auto (Container Apps' default) speaks HTTP/1.1 and HTTP/2. gRPC over plain HTTP/2 (h2c) needs
                // http2 end to end; Aspire marks such a binding with transport http2.
                ["transport"] = httpPort.Transport == "http2" ? "http2" : "auto",
                // Internal calls use plain http://<app>; only external traffic is forced to HTTPS.
                ["allowInsecure"] = !(app.IngressType == AcaIngressType.External && httpPort.IsExternal)
            };

            // Canary and blue-green keep the old revision running next to the new one; once a
            // rollout is done, all traffic goes to the latest revision again.
            // Single is the default, but written out so an app that ran a canary before goes back to it.
            config["activeRevisionsMode"] = app.Rollout.IsProgressive ? "Multiple" : "Single";
            if (app.Rollout.IsProgressive)
            {
                ingress["traffic"] = new[] { new Dictionary<string, object> { ["latestRevision"] = true, ["weight"] = 100 } };
            }

            // Other HTTP and TCP bindings (a management, metrics or gRPC port next to the main one) as extra ports.
            if (AdditionalPorts(app) is { Count: > 0 } extra)
            {
                ingress["additionalPortMappings"] = extra.Select(PortMapping).ToArray();
            }

            config["ingress"] = ingress;
        }
        else if (TcpPorts(app) is { Count: > 0 } tcp)
        {
            var main = tcp[0];
            var rest = tcp.Skip(1).ToList();
            // A TCP service (Redis, Postgres): without ingress, no other app could reach it. Other apps
            // in the environment reach it at <app-name>:<port>, the port it listens on. Internal only:
            // external TCP ingress needs an environment with its own virtual network.
            var ingress = new Dictionary<string, object>
            {
                ["external"] = false,
                ["transport"] = "tcp",
                ["targetPort"] = main.ContainerPort,
                ["exposedPort"] = main.ContainerPort
            };
            if (rest.Count > 0)
            {
                ingress["additionalPortMappings"] = rest.Select(PortMapping).ToArray();
            }

            config["activeRevisionsMode"] = "Single";
            config["ingress"] = ingress;
        }

        // Aspire does the same. The Azure CLI leaves this out; see EnsureDataProtectionAsync.
        if (app.IsProjectService)
        {
            config["runtime"] = new Dictionary<string, object> { ["dotnet"] = new Dictionary<string, object> { ["autoConfigureDataProtection"] = true } };
        }

        // ACR registry credential
        if (acaConfig.AcrLoginServer is not null)
        {
            config["registries"] = new[]
            {
                new Dictionary<string, string>
                {
                    ["server"] = acaConfig.AcrLoginServer,
                    ["identity"] = acaConfig.AcrIdentityResourceId ?? "system"
                }
            };
        }

        // Dapr is part of the configuration: directly under properties, Container Apps doesn't read it
        // and the app runs without a sidecar.
        if (app.DaprEnabled)
        {
            var dapr = new Dictionary<string, object?>
            {
                ["enabled"] = true,
                ["appId"] = app.DaprAppId ?? app.Name,
                // Written out although http is the default: an update keeps what the spec leaves out, such as an earlier grpc.
                ["appProtocol"] = app.DaprAppProtocol ?? "http"
            };
            // A worker listens on no port: Dapr then only serves the app's own calls.
            if (app.DaprAppPort is { } appPort)
            {
                dapr["appPort"] = appPort;
            }

            config["dapr"] = dapr;
        }

        return config;
    }
}
