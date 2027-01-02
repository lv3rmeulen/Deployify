using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Yaml;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Compose;

/// <summary>
/// Generates Docker Compose YAML files from Aspire resources.
///
/// Output structure per service:
///   {outputDir}/{serviceName}/compose.yml   — service definition
///   {outputDir}/{serviceName}/.env          — env vars (if enabled)
///
/// Plus a merged file:
///   {outputDir}/compose.yml                 — all services combined
/// </summary>
public sealed partial class ComposeFileGenerator(ILogger? logger = null)
{
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    private static readonly UTF8Encoding s_utf8NoBom = new(false);

    public async Task<IReadOnlyList<ComposeService>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        ComposeTargetConfig composeConfig, CancellationToken ct = default)
    {
        if (!composeConfig.GenerateMergedFile && _warned.Add("generateMergedFile"))
        {
            logger?.LogWarning(
                "compose.generateMergedFile is deprecated and ignored: apply, rollouts and jobs all need the merged compose.yml, " +
                "so it is always written. Remove the setting; it goes away in a later release.");
        }

        if (composeConfig.OutputPath != ComposeTargetConfig.DefaultOutputPath && _warned.Add("outputPath"))
        {
            logger?.LogWarning(
                "compose.outputPath is deprecated and not used: the compose files go to the environment's outputPath. " +
                "Remove the setting, or set outputPath on the environment instead; it goes away in a later release.");
        }

        var services = new List<ComposeService>();
        var ports = ServicePorts.Assign(manifest, composeConfig.BasePort);

        // Services share one Compose network and reach each other by service name.
        var resolver = new PlaceholderResolver(manifest, ports, new EndpointStrategy(), ParameterResolution.For(config));

        var order = ComposeDependencies.Order(manifest, (service, dependency) =>
        {
            if (_warned.Add($"wait:{service}:{dependency}"))
            {
                logger?.LogWarning("{Service} doesn't wait for {Dependency} to start: they wait for each other.", service, dependency);
            }
        });

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);

            var svc = new ComposeService
            {
                Name = name,
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Replicas = overrides?.Count ?? ResourceReplicas.Read(resource) ?? 1,
                ReplicasFromAppHost = overrides?.Count is null,
                RestartPolicy = composeConfig.RestartPolicy,
                IsProjectService = resource.IsProject
            };

            svc.Image = ServiceImage.For(name, resource, config);

            // Values that contain a secret parameter are kept apart and stored the target's own way.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            svc.Env = env.Plain;
            svc.SecretEnv = env.Secrets;

            // Ports — each binding has a unique port. Only external ones are published on the host
            // (see PortMapping); the others are reached over the project network.
            if (resource.Bindings is not null)
            {
                foreach (var (label, binding) in resource.Bindings)
                {
                    var port = ports[(name, label)];
                    svc.Ports.Add(new ComposePort
                    {
                        HostPort = port,
                        ContainerPort = port,
                        Protocol = binding.Protocol?.ToLowerInvariant() == "udp" ? "udp" : "tcp",
                        RequestedHostPort = binding.Port,
                        IsHttp = binding.IsHttp,
                        IsExternal = binding.IsExternal
                    });
                }
            }

            var probes = HttpProbe.Read(name, resource, label => ports[(name, label)]);
            if (composeConfig.GenerateHealthChecks)
            {
                // Docker never restarts an unhealthy container, so the readiness probe is the one to check.
                svc.HealthCheck = HttpProbes.One(name, probes, "Compose", restarts: false, _ => true, "", _ => { });
                svc.StartSeconds = HttpProbes.StartSeconds(probes);
            }
            else if (probes.Count > 0 && _warned.Add(name))
            {
                logger?.LogWarning(
                    "The health probes of {Service} are left out: Compose runs a check inside the container, which needs a shell there. " +
                    "If its image has one, set compose.generateHealthChecks to true.", name);
            }

            svc.DependsOn = order[name];
            svc.Uses = ComposeDependencies.All(manifest, name);

            foreach (var file in ContainerFiles.Read(resource)?.Files ?? [])
            {
                var content = await resolver.Expressions.ResolveAsync(file.Content ?? "", ct);
                svc.Files.Add(new ComposeFileEntry(ConfigName(name, file.Path, content), file.Path, content, file.Mode, file.Uid, file.Gid));
            }

            if (resource.HasDaprSidecar)
            {
                svc.DaprEnabled = true;
                svc.DaprAppId = resource.DaprAppId ?? name;
                (svc.DaprAppPort, svc.DaprAppProtocol) = DaprEndpoint.For(resource, label => ports[(name, label)]);
                if (resource.Annotations!.TryGetValue(DaprConstants.HttpPortAnnotation, out var hp)
                    && int.TryParse(hp, out var httpP))
                {
                    svc.DaprHttpPort = httpP;
                }

                if (resource.Annotations!.TryGetValue(DaprConstants.GrpcPortAnnotation, out var gp)
                    && int.TryParse(gp, out var grpcP))
                {
                    svc.DaprGrpcPort = grpcP;
                }

                svc.DaprVersion = config.Dapr.DaprVersion;
            }

            // The container's entrypoint and arguments from the AppHost (WithEntrypoint, WithArgs).
            if (resource.ExtensionData is { } ext)
            {
                if (ext.TryGetValue("entrypoint", out var entrypoint) && entrypoint.ValueKind == System.Text.Json.JsonValueKind.String &&
                    entrypoint.GetString() is { Length: > 0 } command)
                {
                    svc.Entrypoint = await resolver.Expressions.ResolveAsync(command, ct);
                }

                if (ext.TryGetValue("args", out var args) && args.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == System.Text.Json.JsonValueKind.String))
                    {
                        svc.Args.Add(await resolver.Expressions.ResolveAsync(arg.GetString()!, ct));
                    }
                }
            }

            // The AppHost's volumes and bind mounts. compose.volumes only declares volumes (and their
            // drivers); a service mounts one through compose.bindMounts ("data:/app/data").
            svc.Mounts.AddRange(ComposeVolumes.Read(name, resource));

            if (composeConfig.BindMounts.TryGetValue(name, out var mounts))
            {
                svc.BindMounts.AddRange(mounts);
            }

            if (composeConfig.GenerateProfiles)
            {
                // Your own code (projects and Dockerfile builds) runs from source in dev.
                svc.Profiles = resource.IsBuiltImage ? ["prod"] : ["dev", "prod"];
            }

            await ApplySettingsAsync(svc, resource, composeConfig, resolver, ct);
            services.Add(svc);
        }

        foreach (var listed in (composeConfig.Services?.Keys ?? Enumerable.Empty<string>()).Where(s =>
                     !manifest.Resources.Any(r => string.Equals(r.Key, s, StringComparison.OrdinalIgnoreCase))))
        {
            if (_warned.Add($"services:{listed}"))
            {
                logger?.LogWarning("compose.services has settings for '{Service}', but the AppHost has no such resource.", listed);
            }
        }

        CheckReplicas(services, composeConfig);
        AssignHostPorts(services, composeConfig);
        Unresolved = [.. resolver.Unresolved];
        return services;
    }

    /// <summary>
    /// The service's own settings: the AppHost's (<c>WithDeployifyCompose</c>), then the environment's
    /// (<c>compose.services</c>), each over what is there already.
    /// </summary>
    private async Task ApplySettingsAsync(
        ComposeService svc, AspireResource resource, ComposeTargetConfig composeConfig, PlaceholderResolver resolver, CancellationToken ct)
    {
        if (AspireCustomizations.Has(resource, AspireCustomizations.Compose) && _warned.Add($"customized:{svc.Name}"))
        {
            logger?.LogWarning(
                "{Service} is customized with {Method} in the AppHost, which only Aspire's own Docker Compose deployment applies. Deployify leaves " +
                "it out; use WithDeployifyCompose in the AppHost or compose.services instead.", svc.Name, AspireCustomizations.Compose);
        }

        var environment = composeConfig.Services?.FirstOrDefault(s => string.Equals(s.Key, svc.Name, StringComparison.OrdinalIgnoreCase)).Value;
        foreach (var settings in new[] { ComposeServiceSettings.FromManifest(resource), environment }.OfType<ComposeServiceSettings>())
        {
            var fields = settings.ToFields(svc.Name);
            await ComposeServiceSettings.ResolveAsync(fields, async text =>
            {
                var value = await resolver.Expressions.ResolveAsync(text, ct);
                if (value.IsSecret)
                {
                    svc.SecretSettings.Add(value);
                }

                return value;
            }, Argument);
            if (fields.Count > 0)
            {
                svc.Settings.Add(fields);
            }
        }
    }

    /// <summary>Placeholders from the last <see cref="Generate"/> call that could not be resolved.</summary>
    public IReadOnlyList<string> Unresolved { get; private set; } = [];

    public async Task<string> WriteServiceFileAsync(
        ComposeService svc,
        string outputDirectory,
        ComposeTargetConfig composeConfig,
        CancellationToken ct = default)
    {
        var dir = Path.Combine(outputDirectory, svc.Name);
        Directory.CreateDirectory(dir);

        var yaml = RenderServiceFile(svc, composeConfig);
        var path = Path.Combine(dir, "compose.yml");
        await File.WriteAllTextAsync(path, yaml, s_utf8NoBom, ct);
        svc.ComposeFilePath = path;

        // Compose reads the .env file next to a compose file to fill in ${...}. Secret arguments always
        // need theirs; secret env values only when env is inline.
        var argumentVariables = ArgumentVariables([svc]);
        if (composeConfig.GenerateEnvFile && HasEnv(svc))
        {
            // The service's env file is that same .env: its arguments' parameters go in it too.
            var envPath = Path.Combine(dir, ".env");
            await WriteEnvFileAsync(svc, envPath, argumentVariables, ct);
            svc.EnvFilePath = envPath;
        }
        else if ((!composeConfig.GenerateEnvFile && svc.SecretEnv.Count > 0) || argumentVariables.Count > 0)
        {
            // Secrets appear in compose.yml as ${Parameters__x}; Compose reads the values from the .env
            // file next to the compose file.
            var variables = composeConfig.GenerateEnvFile ? argumentVariables : Merge(InterpolationVariables([svc]), argumentVariables);
            await WriteInterpolationEnvFileAsync(Path.Combine(dir, ".env"), variables, ct);
        }
        else
        {
            // No env file any more (the secrets went, or env is inline now): don't leave the old one behind.
            DeleteIfGenerated(Path.Combine(dir, ".env"), GeneratedMarker);
        }

        return path;
    }

    public async Task<string> WriteMergedFileAsync(
        IReadOnlyList<ComposeService> services,
        string outputDirectory,
        ComposeTargetConfig composeConfig,
        CancellationToken ct = default)
    {
        var yaml = RenderMergedFile(services, composeConfig);
        var path = Path.Combine(outputDirectory, "compose.yml");
        await File.WriteAllTextAsync(path, yaml, s_utf8NoBom, ct);

        // No service reads this .env as its env file: it only fills in compose.yml's ${...}.
        var variables = composeConfig.GenerateEnvFile
            ? ArgumentVariables(services)
            : Merge(InterpolationVariables(services), ArgumentVariables(services));
        if (variables.Count > 0)
        {
            await WriteInterpolationEnvFileAsync(Path.Combine(outputDirectory, ".env"), variables, ct);
        }
        else
        {
            DeleteIfGenerated(Path.Combine(outputDirectory, ".env"), GeneratedMarker);
        }

        // The merged file names every service: files of the ones no longer in the AppHost can go.
        RemoveStaleServiceFiles(services, outputDirectory);

        return path;
    }

    // ── Compose files ─────────────────────────────────────────────────────────

    private static string RenderServiceFile(ComposeService svc, ComposeTargetConfig cfg)
    {
        var services = new Dictionary<string, ComposeServiceDefinition>(StringComparer.Ordinal);
        // No depends_on: the services it names are in other files, and Compose refuses a file that names
        // a service it doesn't define. The merged file, which apply uses, has them.
        AddService(services, svc, cfg, envFileRef: "./.env", withDependencies: false);

        // Declare the named volumes this service uses.
        var volumes = ComposeVolumes.Declared([svc], cfg).ToDictionary(v => v.Key, v => Volume(v.Value), StringComparer.Ordinal);

        return Render(
            [$"Generated by deployify — service: {svc.Name}", "Do not edit manually. Re-run 'deployify generate' to update."],
            services, volumes, Configs([svc]), cfg);
    }

    private static string RenderMergedFile(IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg)
    {
        var definitions = new Dictionary<string, ComposeServiceDefinition>(StringComparer.Ordinal);
        foreach (var svc in services)
        {
            AddService(definitions, svc, cfg, envFileRef: $"./{svc.Name}/.env");
        }

        return Render(
            ["Generated by deployify — merged compose file", "Apply with: deployify apply --target compose"],
            definitions,
            MergedVolumes(services, cfg),
            Configs(services),
            cfg);
    }

    private static Dictionary<string, ComposeConfigDefinition> Configs(IEnumerable<ComposeService> services)
        => services.SelectMany(s => s.Files).ToDictionary(
            f => f.Name, f => new ComposeConfigDefinition { Content = Argument(f.Content) }, StringComparer.Ordinal);

    /// <summary><c>{service}-{hash}</c>, with a hash of the path and the content, secrets included.</summary>
    private static string ConfigName(string service, string path, ResolvedValue content)
        => $"{service}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}\n{content}")))[..12]}";

    /// <summary>The volumes the services use, and every one the target config declares, sorted by name.</summary>
    private static Dictionary<string, ComposeVolumeDefinition?> MergedVolumes(IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg)
    {
        var declared = ComposeVolumes.Declared(services, cfg);
        foreach (var (name, driver) in cfg.Volumes)
        {
            declared.TryAdd(name, driver);
        }

        return declared.OrderBy(v => v.Key, StringComparer.Ordinal)
            .ToDictionary(v => v.Key, v => Volume(v.Value), StringComparer.Ordinal);
    }

    /// <summary>
    /// A header comment, then services, volumes and networks, each section separated by a blank line.
    /// </summary>
    /// <remarks>
    /// Every file Deployify writes (the merged file, the per-service files and the run-once jobs' files)
    /// joins the same network: the one named <see cref="ComposeTargetConfig.ProjectName"/>, which Deployify
    /// creates before it runs Compose, declared <c>external</c>. A network Compose made itself would be
    /// named <c>{project}_{network}</c>, so a job run from its own file would land on another network
    /// than the services and couldn't reach them by name.
    /// </remarks>
    private static string Render(
        IEnumerable<string> header,
        Dictionary<string, ComposeServiceDefinition> services,
        Dictionary<string, ComposeVolumeDefinition?> volumes,
        Dictionary<string, ComposeConfigDefinition> configs,
        ComposeTargetConfig cfg,
        bool portable = false)
    {
        var sb = new StringBuilder();
        foreach (var line in header)
        {
            sb.Append("# ").Append(line).Append('\n');
        }

        if (portable)
        {
            sb.Append("\nname: ").Append(cfg.ProjectName).Append('\n'); // no -p on the command line, as Deployify gives
        }

        // A blank line between services, as people write Compose files by hand.
        var model = new ComposeFileServices { Services = services };
        var servicesYaml = services.Values.Any(s => s.Settings.Count > 0)
            ? YamlWriter.SnakeCase.Serialize(model, root => ComposeSettingsOverlay.Apply(root, services))
            : YamlWriter.SnakeCase.Serialize(model);
        sb.Append('\n').Append(ServiceStart().Replace(servicesYaml, "\n$0").Replace("services:\n\n", "services:\n"));
        if (volumes.Count > 0)
        {
            sb.Append('\n').Append(YamlWriter.SnakeCase.Serialize(new ComposeFileVolumes { Volumes = volumes }));
        }

        if (configs.Count > 0)
        {
            sb.Append('\n').Append(YamlWriter.SnakeCase.Serialize(new ComposeFileConfigs { Configs = configs }));
        }

        sb.Append('\n').Append(YamlWriter.SnakeCase.Serialize(new ComposeFileNetworks
        {
            Networks = ComposeSettingsOverlay.ExtraNetworks(services.Values).Prepend(cfg.ProjectName).Distinct(StringComparer.Ordinal)
                .ToDictionary(n => n, n => portable && n == cfg.ProjectName
                    ? new ComposeNetworkDefinition { Driver = "bridge" } // nobody has created it, so Compose does
                    : new ComposeNetworkDefinition { External = true }, StringComparer.Ordinal)
        }));
        return sb.ToString();
    }

    /// <summary>A line that starts a service: a key indented by exactly two spaces.</summary>
    [GeneratedRegex(@"(?m)^  [^ \n]")]
    private static partial Regex ServiceStart();

    private static ComposeVolumeDefinition? Volume(string? driver) => driver is null ? null : new ComposeVolumeDefinition { Driver = driver };

    private static void AddService(
        Dictionary<string, ComposeServiceDefinition> services, ComposeService svc, ComposeTargetConfig cfg, string envFileRef, bool withDependencies = true)
    {
        Dictionary<string, Quoted>? environment = null;
        if (HasEnv(svc) && !cfg.GenerateEnvFile)
        {
            environment = new Dictionary<string, Quoted>(StringComparer.Ordinal);
            foreach (var (k, v) in svc.Env)
            {
                environment[k] = EscapeInterpolation(v);
            }

            // Secret parameters become ${VAR} references, filled in from .env by Compose.
            foreach (var (k, v) in svc.SecretEnv)
            {
                environment[k] = v.Render(p => "${" + ResolvedEnvironment.VariableName(p) + "}", text: EscapeInterpolation);
            }
        }

        services[svc.Name] = new ComposeServiceDefinition
        {
            Settings = svc.Settings,
            IsJob = svc.IsJob,
            Image = ImageReference.Format(svc.Image!, svc.ImageTag),
            Entrypoint = svc.Entrypoint is { } entrypoint ? [Argument(entrypoint)] : null,
            Command = svc.Args.Count > 0 ? [.. svc.Args.Select(Argument)] : null,
            Restart = svc.RestartPolicy,
            Profiles = svc.Profiles.Count > 0 ? [.. svc.Profiles] : null,
            Ports = svc.Ports.Select(p => PortMapping(p, cfg)).OfType<string>().Select(m => new Quoted(m)).ToList() is { Count: > 0 } published
                ? published
                : null,
            // Env: the .env file when one is generated, otherwise inline.
            EnvFile = HasEnv(svc) && cfg.GenerateEnvFile ? [envFileRef] : null,
            Environment = environment,
            Volumes = svc.Mounts.Count > 0 || svc.BindMounts.Count > 0
                ?
                [
                    .. svc.Mounts.Select(m => new ComposeMountDefinition
                    {
                        Type = m.Type, Source = m.Source, Target = m.Target, ReadOnly = m.ReadOnly ? true : null
                    }),
                    .. svc.BindMounts
                ]
                : null,
            Configs = svc.Files.Count > 0
                ?
                [
                    .. svc.Files.Select(f => new ComposeServiceConfig
                    {
                        Source = f.Name, Target = EscapeInterpolation(f.Path), Mode = f.Mode,
                        Uid = f.Uid.ToString(CultureInfo.InvariantCulture), Gid = f.Gid.ToString(CultureInfo.InvariantCulture)
                    })
                ]
                : null,
            Deploy = svc.Replicas == 1 ? null : new ComposeDeploy { Replicas = svc.Replicas },
            Healthcheck = Healthcheck(svc),
            Networks = [cfg.ProjectName],
            // Wait for the container to start. (A service_healthy condition would need an
            // in-container healthcheck command, which most images can't run.)
            DependsOn = withDependencies && svc.DependsOn.Count + svc.AfterJobs.Count > 0
                ? svc.DependsOn.Select(d => (Name: d, Condition: "service_started"))
                    .Concat(svc.AfterJobs.Select(j => (Name: j, Condition: "service_completed_successfully")))
                    .ToDictionary(d => d.Name, d => new ComposeDependency { Condition = d.Condition }, StringComparer.Ordinal)
                : null
        };

        if (svc.DaprEnabled)
        {
            services[$"{svc.Name}-dapr"] = DaprSidecar(svc, cfg);
        }
    }

    private static ComposeHealthcheck? Healthcheck(ComposeService svc)
    {
        if (svc.HealthCheck is not { Settings: var settings } probe)
        {
            return null;
        }

        static string? Seconds(long? value) => value >= 1 ? value.Value.ToString(CultureInfo.InvariantCulture) + "s" : null;
        return new ComposeHealthcheck
        {
            Test = [new Quoted("CMD-SHELL"), new Quoted(EscapeInterpolation(HttpProbes.ShellCommand(probe)))],
            Interval = Seconds(settings.PeriodSeconds),
            Timeout = Seconds(settings.TimeoutSeconds),
            Retries = settings.FailureThreshold >= 1 ? settings.FailureThreshold : null,
            StartPeriod = Seconds(Math.Max(settings.InitialDelaySeconds ?? 0, svc.StartSeconds))
        };
    }

    /// <summary>
    /// The variables that secret arguments, a secret entrypoint and files with secrets refer to as <c>${…}</c>, with
    /// their values. An argument or a file without a secret is written as it is.
    /// </summary>
    public static SortedDictionary<string, string> ArgumentVariables(IEnumerable<ComposeService> services)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in services
                     .SelectMany(s => s.Args.Append(s.Entrypoint).OfType<ResolvedValue>().Concat(s.Files.Select(f => f.Content)))
                     .Where(v => v.IsSecret)
                     .SelectMany(v => v.Parameters))
        {
            result[ResolvedEnvironment.VariableName(part)] = part.Value;
        }

        // And those in the services' own settings.
        foreach (var part in services.SelectMany(s => s.SecretSettings).SelectMany(v => v.Parameters))
        {
            result[ResolvedEnvironment.VariableName(part)] = part.Value;
        }

        return result;
    }

    private static SortedDictionary<string, string> Merge(SortedDictionary<string, string> a, SortedDictionary<string, string> b)
    {
        var merged = new SortedDictionary<string, string>(a, StringComparer.Ordinal);
        foreach (var (k, v) in b)
        {
            merged[k] = v;
        }

        return merged;
    }

    /// <summary>An argument as the compose file has it: a secret one refers to its parameters as <c>${…}</c>.</summary>
    private static string Argument(ResolvedValue value)
        => value.IsSecret
            ? value.Render(p => "${" + ResolvedEnvironment.VariableName(p) + "}", text: EscapeInterpolation)
            : EscapeInterpolation(value.ToString());

    private static async Task WriteEnvFileAsync(
        ComposeService svc, string path, IReadOnlyDictionary<string, string> argumentVariables, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# .env for {svc.Name} — generated by deployify");
        sb.AppendLine("# Do not commit secrets to source control.");
        sb.AppendLine();
        foreach (var (k, v) in svc.Env)
        {
            sb.AppendLine($"{k}={EscapeEnvValue(v)}");
        }

        foreach (var (k, v) in svc.SecretEnv)
        {
            sb.AppendLine($"{k}={EscapeEnvValue(v.ToString())}");
        }

        if (argumentVariables.Count > 0)
        {
            // Compose reads this file to fill in the arguments' ${...} too.
            sb.AppendLine();
            sb.AppendLine("# Secret parameters compose.yml refers to");
            foreach (var (k, v) in argumentVariables)
            {
                sb.AppendLine($"{k}={EscapeEnvValue(v)}");
            }
        }

        await WriteSecretFileAsync(path, sb.ToString(), ct);
    }

    /// <summary>
    /// The variables that secret env values refer to as <c>${…}</c> when env is written
    /// inline, with their values. Keyed by <see cref="ResolvedEnvironment.VariableName"/>.
    /// </summary>
    public static SortedDictionary<string, string> InterpolationVariables(IEnumerable<ComposeService> services)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in services.SelectMany(s => s.SecretEnv.Values).SelectMany(v => v.Parameters))
        {
            result[ResolvedEnvironment.VariableName(part)] = part.Value;
        }

        return result;
    }

    private static async Task WriteInterpolationEnvFileAsync(
        string path, IReadOnlyDictionary<string, string> variables, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Secret parameters for compose.yml — generated by deployify");
        sb.AppendLine("# Do not commit this file to source control.");
        sb.AppendLine();
        foreach (var (k, v) in variables)
        {
            sb.AppendLine($"{k}={EscapeEnvValue(v)}");
        }

        await WriteSecretFileAsync(path, sb.ToString(), ct);
    }

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>
    /// Writes a file that may hold secrets, readable by the owner only on Unix. A new file is created with
    /// that mode, and an existing one gets it before it is written, so the secrets are never readable by
    /// others, not even between writing and restricting the file.
    /// </summary>
    internal static async Task WriteSecretFileAsync(string path, string content, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(path, content, s_utf8NoBom, ct);
            return;
        }

        if (File.Exists(path))
        {
            File.SetUnixFileMode(path, OwnerOnly);
        }

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = OwnerOnly };
        await using var stream = new FileStream(path, options);
        await using var writer = new StreamWriter(stream, s_utf8NoBom);
        await writer.WriteAsync(content.AsMemory(), ct);
    }

    /// <summary>The first line of every .env file Deployify writes contains this; a file without it isn't touched.</summary>
    private const string GeneratedMarker = "generated by deployify";

    /// <summary>The first line of every per-service compose file Deployify writes.</summary>
    private const string ServiceFileHeader = "# Generated by deployify — service:";

    /// <summary>Deletes <paramref name="path"/> when it is a file Deployify wrote (its first line says so).</summary>
    private static void DeleteIfGenerated(string path, string marker)
    {
        if (File.Exists(path) && File.ReadLines(path).FirstOrDefault() is { } first &&
            first.Contains(marker, StringComparison.Ordinal))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// Removes the files of services that are no longer generated: a folder of the output directory whose
    /// <c>compose.yml</c> Deployify wrote for a service not in <paramref name="services"/> loses that file
    /// and its <c>.env</c>, which can hold the service's secrets, and the folder goes when it is then empty.
    /// Run-once jobs write theirs again when they run. Folders Deployify didn't write are left alone.
    /// </summary>
    internal static void RemoveStaleServiceFiles(IReadOnlyList<ComposeService> services, string outputDirectory)
    {
        if (!Directory.Exists(outputDirectory))
        {
            return;
        }

        var current = services.Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var dir in Directory.EnumerateDirectories(outputDirectory))
        {
            var name = Path.GetFileName(dir);
            var compose = Path.Combine(dir, "compose.yml");
            if (name.StartsWith('.') || current.Contains(name) || !File.Exists(compose) ||
                File.ReadLines(compose).FirstOrDefault()?.StartsWith(ServiceFileHeader, StringComparison.Ordinal) != true)
            {
                continue;
            }

            DeleteIfGenerated(Path.Combine(dir, ".env"), GeneratedMarker);
            File.Delete(compose);
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
    }

    private static bool HasEnv(ComposeService svc) => svc.Env.Count > 0 || svc.SecretEnv.Count > 0;

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Refuses a <c>count</c> Compose can't run: every container of a service would publish the same host
    /// port, and a Dapr sidecar shares the network of one container only. When the number is the AppHost's
    /// (<c>WithReplicas</c>), which is the same for every environment, the service runs one container
    /// instead, with a warning. A count of 0 stops the service.
    /// </summary>
    internal void CheckReplicas(IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg)
    {
        foreach (var svc in services.Where(s => s.Replicas > 1))
        {
            var reason = svc.Ports.FirstOrDefault(p => PortMapping(p, cfg) is not null) is { } port
                ? $"publishes {port.ContainerPort}/{port.Protocol} on the Docker host, where only one container can have a port"
                : svc.DaprEnabled ? "has a Dapr sidecar, which shares the network of one container only"
                : null;
            if (reason is null)
            {
                continue;
            }

            if (!svc.ReplicasFromAppHost)
            {
                throw new InvalidOperationException(
                    $"{svc.Name} has a count of {svc.Replicas}, but {reason}. Use a count of 1" +
                    (svc.DaprEnabled ? "." : ", or publish no port (services reach it by name)."));
            }

            if (_warned.Add($"replicas:{svc.Name}"))
            {
                logger?.LogWarning("{Service} runs one container, not the {Replicas} replicas of the AppHost: it {Reason}.",
                    svc.Name, svc.Replicas, reason);
            }

            svc.Replicas = 1;
        }
    }

    /// <summary>
    /// Gives every published port a host port of its own. Containers listen on their own ports, so two
    /// databases can both use 5432 inside, but the Docker host has one 5432 (per protocol; loopback and
    /// every-address publishing share it). A host port the AppHost asks for (<c>port</c>) is kept, and
    /// two that ask for the same one stop the run. Any other port keeps its container port on the host
    /// when that's free, and otherwise takes the next free one above it, with a warning. Ports are
    /// handed out in manifest order, so the same manifest always gets the same host ports. Services
    /// reach each other over the project network on container ports, so this changes nothing for them.
    /// </summary>
    internal void AssignHostPorts(IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg)
    {
        var published = services
            .SelectMany(s => s.Ports.Select(p => (Service: s.Name, Port: p)))
            .Where(x => PortMapping(x.Port, cfg) is not null)
            .ToList();
        var owners = new Dictionary<(int Port, string Protocol), string>();

        foreach (var (service, port) in published.Where(x => x.Port.RequestedHostPort is not null))
        {
            var key = (port.RequestedHostPort!.Value, port.Protocol);
            if (owners.TryGetValue(key, out var owner))
            {
                throw new InvalidOperationException(
                    $"{owner} and {service} both publish host port {key.Item1}/{key.Protocol} (the port of an endpoint in the AppHost), " +
                    "and the Docker host has only one. Give one of them another port.");
            }

            owners[key] = service;
            port.HostPort = key.Item1;
        }

        foreach (var (service, port) in published.Where(x => x.Port.RequestedHostPort is null))
        {
            var hostPort = port.ContainerPort;
            while (owners.ContainsKey((hostPort, port.Protocol)))
            {
                hostPort++;
            }

            if (hostPort > 65535)
            {
                throw new InvalidOperationException(
                    $"No free host port above {port.ContainerPort}/{port.Protocol} is left for {service}.");
            }

            if (hostPort != port.ContainerPort && _warned.Add($"port:{service}:{port.ContainerPort}/{port.Protocol}"))
            {
                logger?.LogWarning(
                    "{Service} publishes {ContainerPort}/{Protocol} on host port {HostPort}: {Owner} already publishes that port. " +
                    "Set the endpoint's port in the AppHost to choose the host port.",
                    service, port.ContainerPort, port.Protocol, hostPort, owners[(port.ContainerPort, port.Protocol)]);
            }

            owners[(hostPort, port.Protocol)] = service;
            port.HostPort = hostPort;
        }
    }

    /// <summary>
    /// The Compose <c>ports</c> entry for a port, or null when it isn't published. An external endpoint
    /// is published on every address; an internal one only with
    /// <see cref="ComposeTargetConfig.PublishInternalPorts"/>, and then on the loopback address. Docker
    /// writes its own firewall rules for published ports, so a host firewall such as ufw doesn't block them.
    /// </summary>
    internal static string? PortMapping(ComposePort port, ComposeTargetConfig cfg)
        => port.IsExternal ? $"{port.HostPort}:{port.ContainerPort}/{port.Protocol}"
            : cfg.PublishInternalPorts ? $"127.0.0.1:{port.HostPort}:{port.ContainerPort}/{port.Protocol}"
            : null;

    /// <summary>Compose interpolates <c>$</c> in YAML values; <c>$$</c> is a literal dollar.</summary>
    private static string EscapeInterpolation(string value) => value.Replace("$", "$$");

    /// <summary>
    /// Formats a .env value. Single quotes are literal in Compose (no interpolation, no
    /// escapes); values that contain a single quote use double quotes with escaping.
    /// </summary>
    private static string EscapeEnvValue(string value)
    {
        if (value.Length > 0 && !value.Contains('\'') && !value.Contains('\n'))
        {
            return $"'{value}'";
        }

        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "$$")
            .Replace("\n", "\\n") + "\"";
    }

    /// <summary>The Dapr sidecar shares the service's network namespace, so it reaches the app on localhost.</summary>
    private static ComposeServiceDefinition DaprSidecar(ComposeService svc, ComposeTargetConfig cfg)
    {
        var command = new List<string>
        {
            "./daprd",
            "--app-id", svc.DaprAppId ?? svc.Name,
            "--dapr-http-port", svc.DaprHttpPort.ToString(CultureInfo.InvariantCulture),
            "--dapr-grpc-port", svc.DaprGrpcPort.ToString(CultureInfo.InvariantCulture)
        };
        if (svc.DaprAppPort.HasValue)
        {
            command.AddRange(["--app-port", svc.DaprAppPort.Value.ToString(CultureInfo.InvariantCulture)]);
        }

        if (svc.DaprAppProtocol is { } protocol)
        {
            command.AddRange(["--app-protocol", protocol]);
        }

        return new ComposeServiceDefinition
        {
            Image = $"{DaprConstants.SidecarImage}:{svc.DaprVersion}",
            Command = command,
            Restart = svc.RestartPolicy,
            // Wherever its app runs: a sidecar without its app can't start, and an app without its sidecar has no Dapr.
            Profiles = svc.Profiles.Count > 0 ? [.. svc.Profiles] : null,
            NetworkMode = $"service:{svc.Name}",
            DependsOn = new List<string> { svc.Name }
        };
    }
}
