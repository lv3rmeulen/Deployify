using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>Generates Nomad job files (the job API's JSON) from an <see cref="AspireManifest"/>.</summary>
/// <remarks>
/// A Docker or Podman task gets dynamic host ports mapped to its container ports, and a reference
/// to another service gets that service's address and host port from the service catalog at
/// runtime (see <see cref="ServiceDiscovery"/>), so services can run on different nodes, side by
/// side and next to their canaries. With <c>registerServices: false</c> nothing is registered to
/// look up: tasks use host networking and fixed ports, and services reach each other on
/// <c>localhost:&lt;port&gt;</c>, which only works on a single node. A service with a Dapr sidecar
/// keeps host networking and a fixed port too, as the sidecar reaches it on localhost.
/// For mTLS between services use the NomadConsul target, which routes through Consul Connect.
/// </remarks>
public sealed class JobGenerator(ILogger<JobGenerator> logger)
{
    /// <summary>The services.<name> entries already warned about, so each warning shows once.</summary>
    private readonly HashSet<string> _warnedServices = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<object>> GenerateJobsAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => [.. await GenerateAsync(manifest, config, ct)];

    public async Task<string> WriteJobAsync(
        object jobObj, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await WriteJobAsync((NomadJob)jobObj, config, outputDirectory, ct);

    // ── Model generation ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<NomadJob>> GenerateAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var nc = ReadConfig(config);
        // Read up front, so a typo fails even when no service has an HTTP endpoint to check.
        HealthCheckTypes.Parse(nc.HealthCheckType);
        var names = new NomadJobNames(nc.JobPrefix);
        var ports = ServicePorts.Assign(manifest, nc.BasePort);
        // Only services that get a service {} block can be looked up; anything else stays on localhost.
        var discoverable = nc.RegisterServices
            ? manifest.Resources
                .Where(r => r.Value.IsDeployable && r.Value.Bindings is { Count: > 0 })
                .Select(r => r.Key)
                .ToHashSet(StringComparer.Ordinal)
            : [];
        // Of those, the ones on dynamic host ports: their port is looked up too.
        var dynamic = discoverable.Where(n => UsesDynamicPorts(nc, manifest.Resources[n])).ToHashSet(StringComparer.Ordinal);
        // And of those, the ones with ports on both host networks: each port has its own address.
        var mixed = dynamic.Where(n => nc.InternalHostNetwork is not null
                && manifest.Resources[n].Bindings!.Values.Select(b => b.IsExternal).Distinct().Count() > 1)
            .ToHashSet(StringComparer.Ordinal);
        var resolver = new PlaceholderResolver(manifest, ports,
            new EndpointStrategy
            {
                Host = n => discoverable.Contains(n) ? ServiceDiscovery.Token(names.JobId(n)) : "localhost",
                BindingHost = (n, binding) => mixed.Contains(n) ? ServiceDiscovery.Token(names.JobId(n), SanitizeLabel(binding)) : null,
                PortText = (n, binding, containerPort) => dynamic.Contains(n)
                    ? ServiceDiscovery.PortToken(names.JobId(n), SanitizeLabel(binding), containerPort)
                    : null
            },
            ParameterResolution.For(config));

        // Every sidecar gets its own ports, since they share the host network with each other and the apps.
        var daprPorts = DaprSidecar.AssignPorts(manifest, config.Dapr, ports.Values);
        var daprFiles = daprPorts.Count > 0 ? DaprSidecar.Files(config.Dapr, config.StateDirectory) : DaprFiles.None;

        var stopped = discoverable.Where(n => (config.ServiceOverrides.GetValueOrDefault(n)?.Count ?? ResourceReplicas.Read(manifest.Resources[n])) == 0)
            .Select(names.JobId).ToHashSet(StringComparer.Ordinal);
        var jobs = new List<NomadJob>();

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);

            var job = new NomadJob
            {
                Name = name,
                JobId = names.JobId(name),
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Count = overrides?.Count ?? ResourceReplicas.Read(resource) ?? 1,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? [],
                IsProject = resource.IsProject,
                DynamicPorts = UsesDynamicPorts(nc, resource),
                UseHostNetwork = nc.DeploymentMode == NomadDeploymentMode.Docker && !UsesDynamicPorts(nc, resource)
            };

            job.Image = ServiceImage.For(name, resource, config);

            // Values that contain a secret parameter are kept apart and stored the target's own way.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            // Values with another service's address are written by the template, which looks it up.
            job.Env = env.Plain.Where(kv => !ServiceDiscovery.HasReference(kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            job.DiscoveredEnv = env.Plain.Where(kv => ServiceDiscovery.HasReference(kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
            job.SecretEnv = env.Secrets;
            job.StoppedServices = stopped;

            job.Entrypoint = ReadEntrypoint(resource);
            var argsHaveSecret = false;
            foreach (var arg in ReadArgs(resource))
            {
                var resolved = await resolver.Expressions.ResolveAsync(arg, ct);
                var text = resolved.ToString();
                if (ServiceDiscovery.HasReference(text))
                {
                    // Nomad renders templates into files and env vars, not into args.
                    logger.LogWarning(
                        "An argument of {Service} refers to another service's address; it is set to localhost, " +
                        "which only works on a single node. Pass it as an environment variable instead.", name);
                    text = ServiceDiscovery.Replace(text, _ => "localhost");
                }

                job.Args.Add(text);
                argsHaveSecret |= resolved.IsSecret;
            }

            if (argsHaveSecret)
            {
                logger.LogWarning(
                    "An argument of {Service} contains a secret parameter; it is written into the job file. " +
                    "Pass it as an environment variable instead to keep it in Nomad Variables.", name);
            }

            var volumes = NomadVolumes.Read(name, resource, logger);
            if (volumes.Count > 0 && nc.DeploymentMode == NomadDeploymentMode.RawExec)
            {
                logger.LogWarning(
                    "{Service} has a volume, which raw_exec tasks can't mount; it is left out.", name);
            }
            else
            {
                job.Volumes = [.. volumes.Select(v => v with { Source = names.Volume(v.Source) })];
                NomadVolumes.WarnIfShared(name, volumes, job.Count, logger);
            }

            if (resource.Bindings is not null)
            {
                foreach (var (label, binding) in resource.Bindings)
                {
                    var port = ports[(name, label)];
                    job.Ports.Add(new NomadPort
                    {
                        Label = SanitizeLabel(label),
                        Static = job.DynamicPorts ? null : port,
                        To = port,
                        // A port nobody outside should reach goes on the private host network, when there is one.
                        HostNetwork = job.DynamicPorts && !binding.IsExternal ? nc.InternalHostNetwork : null,
                        IsExternal = binding.IsExternal,
                        IsHttp = binding.IsHttp,
                        IsUdp = binding.IsUdp
                    });
                }
            }

            job.Probes = NomadProbes.Read(name, resource, SanitizeLabel);

            if (resource.HasDaprSidecar)
            {
                job.DaprEnabled = true;
                job.DaprAppId = resource.DaprAppId ?? name;
                // The port from Aspire's launch profile is not what the container listens on
                // in a deployment; use the port this job actually serves HTTP on.
                (job.DaprAppPort, job.DaprAppProtocol) = DaprEndpoint.For(resource, label => ports[(name, label)]);
                job.DaprPorts = daprPorts[name];
                job.DaprFiles = daprFiles;
                job.DaprVersion = config.Dapr.DaprVersion;
                // Tell the Dapr SDK in the app where its sidecar listens, unless the app says so itself.
                // (raw_exec runs no sidecar.)
                foreach (var (key, value) in nc.DeploymentMode == NomadDeploymentMode.Docker ? DaprSidecar.AppEnv(job.DaprPorts) : [])
                {
                    if (!job.Env.ContainsKey(key) && !job.DiscoveredEnv.ContainsKey(key) && !job.SecretEnv.ContainsKey(key))
                    {
                        job.Env[key] = value;
                    }
                }
            }

            if (overrides?.ArtifactUrl is not null)
            {
                job.ArtifactUrl = overrides.ArtifactUrl;
                job.ArtifactChecksum = overrides.ArtifactChecksum;
            }

            if (nc.DeploymentMode == NomadDeploymentMode.RawExec)
            {
                if (!resource.IsProject)
                {
                    logger.LogWarning(
                        "{Service} is a container, which raw_exec can't run; its job won't start. Run it with " +
                        "deploymentMode Docker, or outside Nomad.", name);
                }
                else if (job.ArtifactUrl is null)
                {
                    logger.LogWarning(
                        "{Service} has no artifact yet, so its raw_exec job has nothing to run. Run 'deployify package' first.", name);
                }
            }

            jobs.Add(job);
        }

        // Fixed host ports are taken node-wide: two services on the same one never share a node.
        foreach (var clash in jobs.SelectMany(j => j.Ports.Where(p => p.Static is not null).Select(p => (Job: j.Name, Port: p.Static!.Value)))
                     .GroupBy(x => x.Port).Where(g => g.Select(x => x.Job).Distinct().Count() > 1))
        {
            logger.LogWarning(
                "{Services} all take host port {Port}, so Nomad never places them on the same node.",
                string.Join(", ", clash.Select(x => x.Job).Distinct()), clash.Key);
        }

        foreach (var placeholder in resolver.Unresolved)
        {
            logger.LogWarning(
                "Could not resolve {Placeholder}; it is passed to the job unchanged. " +
                "Set the value with a serviceOverrides env entry.", placeholder);
        }

        NomadServiceSettings.WarnUnknown(nc.Services, jobs.Select(j => j.Name), _warnedServices, logger);
        return jobs;
    }

    /// <summary>Writes <c>{job}.nomad.json</c> to <paramref name="outputDirectory"/> and returns its path.</summary>
    public async Task<string> WriteJobAsync(
        NomadJob job, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var filePath = await NomadJobFile.WriteAsync(BuildJob(job, config), outputDirectory, ct);
        logger.LogDebug("Written job to '{FilePath}'.", filePath);
        return filePath;
    }

    // ── Job spec ──────────────────────────────────────────────────────────────

    internal static NomadApiJob BuildJob(NomadJob job, EnvironmentConfig config)
    {
        var nc = ReadConfig(config);
        var rawExec = nc.DeploymentMode == NomadDeploymentMode.RawExec;
        var driver = rawExec ? "raw_exec"
            : config.ContainerRuntime == ContainerRuntime.Podman ? "podman" : "docker";

        var tasks = new List<NomadTask> { MainTask(job, config, nc, rawExec, driver) };

        var daprSidecar = job.DaprEnabled && !rawExec;
        // Dapr sidecar (container runtimes only).
        if (daprSidecar)
        {
            tasks.Add(DaprSidecar.Task(job.Name, job.DaprAppId, new DaprEndpoint(job.DaprAppPort, job.DaprAppProtocol), job.DaprPorts,
                job.DaprVersion, config.Dapr, job.DaprFiles, driver, hostNetwork: job.UseHostNetwork,
                NomadServiceSettings.DaprResources(job.Name, nc.Services, nc.DefaultDaprCpu, nc.DefaultDaprMemory)));
        }

        return new NomadApiJob
        {
            Id = job.JobId,
            Name = job.JobId,
            Namespace = nc.Namespace,
            Datacenters = [.. nc.Datacenters],
            Meta = new NomadJobNames(nc.JobPrefix).Meta(),
            TaskGroups =
            [
                new NomadTaskGroup
                {
                    Name = job.Name,
                    Count = job.Count,
                    Update = UpdateStrategy(nc.AutoRevert, RolloutStrategies.For(config, job.Name), job.Count, nc.Update),
                    Volumes = rawExec ? null : NomadVolumes.Group(job.Volumes),
                    Networks = job.Ports.Count > 0 || daprSidecar
                        ?
                        [
                            new NomadNetwork
                            {
                                Mode = "host",
                                // Fixed host ports, or dynamic ones mapped to the container port, which
                                // let two services that listen on the same port, and a canary next to
                                // the running allocation, share a node.
                                // The Dapr sidecar shares the host network too: its ports are reserved so
                                // Nomad places no other allocation that wants them on the node.
                                ReservedPorts = job.DynamicPorts
                                    ? null
                                    : [.. FixedPorts(job).Select(p => new NomadNetworkPort { Label = p.Label, Value = p.Static ?? 0 }),
                                        .. daprSidecar ? DaprReservedPorts(job.DaprPorts) : []],
                                DynamicPorts = job.DynamicPorts
                                    ? [.. job.Ports.Select(p => new NomadNetworkPort { Label = p.Label, To = p.To ?? 0, HostNetwork = p.HostNetwork })]
                                    : null
                            }
                        ]
                        : null,
                    // Registered at group level so the check addresses the host port directly.
                    Services = nc.RegisterServices && job.Ports.Count > 0
                        ? [Service(job, nc, RolloutStrategies.For(config, job.Name).IsProgressive)]
                        : null,
                    Tasks = tasks
                }
            ]
        };
    }

    /// <summary>
    /// The fixed ports to reserve, each once: Nomad refuses a job that reserves a port twice, as when two
    /// endpoints listen on the same container port. One reservation covers both, TCP and UDP alike. The
    /// service's own port keeps its label, which the service block names.
    /// </summary>
    private static IEnumerable<NomadPort> FixedPorts(NomadJob job)
        => job.Ports.GroupBy(p => p.Static).Select(g => g.FirstOrDefault(p => p == ServicePort(job)) ?? g.First());

    /// <summary>The port the service is registered with: its first HTTP one, else TCP, else the first.</summary>
    private static NomadPort ServicePort(NomadJob job)
        => job.Ports.FirstOrDefault(p => p.IsHttp) ?? job.Ports.FirstOrDefault(p => !p.IsUdp) ?? job.Ports[0];

    private static IEnumerable<NomadNetworkPort> DaprReservedPorts(DaprSidecarPorts ports) =>
    [
        new() { Label = "dapr_http", Value = ports.Http },
        new() { Label = "dapr_grpc", Value = ports.Grpc },
        new() { Label = "dapr_metrics", Value = ports.Metrics }
    ];

    /// <summary>
    /// The update block every Deployify job uses: a rolling update, or for canary and blue-green
    /// the canaries Deployify promotes itself (see <see cref="CanaryCount"/>).
    /// </summary>
    public static NomadUpdateStrategy UpdateStrategy(
        bool autoRevert, RolloutStrategy? strategy = null, int count = 1, NomadUpdateSettings? timings = null)
    {
        var (minHealthy, healthyDeadline, progressDeadline) = (timings ?? new NomadUpdateSettings()).ToNanoseconds();
        return new()
        {
            MinHealthyTime = minHealthy,
            HealthyDeadline = healthyDeadline,
            ProgressDeadline = progressDeadline,
            AutoRevert = autoRevert,
            Canary = strategy is { IsProgressive: true } ? CanaryCount(strategy, count) : null,
            AutoPromote = strategy is { IsProgressive: true } ? false : null
        };
    }

    /// <summary>Tag a canary allocation registers its service with, until it is promoted.</summary>
    public const string CanaryTag = "deployify-canary";

    /// <summary>
    /// Canaries for a strategy: blue-green starts a full second set; a canary starts enough
    /// allocations for its first step's weight next to the <paramref name="count"/> running ones
    /// (c / (count + c), at least one). Nomad can't change the number later, so later steps only wait.
    /// </summary>
    public static int CanaryCount(RolloutStrategy strategy, int count)
    {
        count = Math.Max(1, count);
        if (strategy.Kind == RolloutStrategyKind.BlueGreen)
        {
            return count;
        }

        var weight = strategy.Steps.Count > 0 ? strategy.Steps[0].Weight : RolloutStrategy.DefaultCanaryWeight;
        return Math.Max(1, (int)Math.Ceiling(count * weight / (double)(100 - weight) - 1e-9));
    }

    private static NomadService Service(NomadJob job, NomadTargetConfig nc, bool canaryTags = false)
    {
        var servicePort = ServicePort(job);
        // Nothing accepts a TCP connection on a UDP port, and Nomad has no check for one.
        var checkType = servicePort.IsUdp ? HealthCheckTypes.None : HealthCheckTypes.ForPort(nc.HealthCheckType, servicePort.IsHttp);
        // The host ports of a service on dynamic ports, for ServiceDiscovery, and their addresses when
        // they are on different host networks: a service registers only the address of its PortLabel.
        List<string> tags = job.DynamicPorts ? ServiceDiscovery.PortTags(job.Ports.Select(p => p.Label)) : [];
        if (job.Ports.Select(p => p.HostNetwork).Distinct().Count() > 1)
        {
            tags.AddRange(ServiceDiscovery.AddressTags(job.Ports.Select(p => p.Label)));
        }

        var checks = new List<NomadServiceCheck>();
        if (checkType != HealthCheckTypes.None && !NomadProbes.ReplaceEnvironmentCheck(job.Probes))
        {
            checks.Add(new NomadServiceCheck
            {
                Type = checkType == "http" ? "http" : "tcp",
                Path = checkType == "http" ? nc.HealthCheckPath : null,
                Interval = NomadDuration.Parse(nc.HealthCheckInterval),
                Timeout = NomadDuration.Parse(nc.HealthCheckTimeout),
                CheckRestart = NomadProbes.EnvironmentRestart(nc, job.Probes)
            });
        }

        if (HealthCheckTypes.Parse(nc.HealthCheckType) != HealthCheckTypes.None)
        {
            var consul = string.Equals(nc.ServiceProvider, "consul", StringComparison.OrdinalIgnoreCase);
            checks.AddRange(job.Probes.Where(p => p.Settings.Type != ResourceProbe.Startup)
                .Select(p => NomadProbes.Check(p, nc, job.Probes, consul, CheckPort(job, servicePort, p.Port))));
        }

        return new NomadService
        {
            Name = job.JobId,
            PortLabel = servicePort.Label,
            Provider = nc.ServiceProvider,
            Tags = tags.Count > 0 ? tags : null,
            // Canary allocations register these instead of their tags, so they carry the ports too.
            CanaryTags = canaryTags ? [CanaryTag, .. tags] : null,
            Checks = checks.Count > 0 ? checks : null
        };
    }

    /// <summary>
    /// The port label of a check, or null for the service's own port. Endpoints that share a fixed port share one
    /// reservation (see <see cref="FixedPorts"/>), so the check takes the label of that.
    /// </summary>
    private static string? CheckPort(NomadJob job, NomadPort servicePort, string label)
    {
        if (!job.DynamicPorts)
        {
            var port = job.Ports.First(p => p.Label == label).Static;
            label = FixedPorts(job).First(p => p.Static == port).Label;
        }

        return label == servicePort.Label ? null : label;
    }

    /// <summary>
    /// Restarts a task after three failed checks, not counting those within <paramref name="grace"/> (the
    /// <c>healthCheckGrace</c> setting) of its start. Unset, that is the update block's healthy deadline: both
    /// count from before the image is pulled, so a shorter grace would restart a task that still has time.
    /// </summary>
    public static NomadCheckRestart CheckRestart(string? grace, NomadUpdateSettings? timings) => new()
    {
        Limit = 3,
        Grace = string.IsNullOrWhiteSpace(grace) ? (timings ?? new NomadUpdateSettings()).ToNanoseconds().HealthyDeadline : ParseGrace(grace)
    };

    private static long ParseGrace(string grace)
    {
        long ns;
        try
        {
            ns = NomadDuration.Parse(grace);
        }
        catch (FormatException ex)
        {
            throw new FormatException($"healthCheckGrace: {ex.Message}", ex);
        }

        return ns >= 0 ? ns : throw new FormatException($"healthCheckGrace can't be negative ('{grace}').");
    }

    private static NomadTask MainTask(NomadJob job, EnvironmentConfig config, NomadTargetConfig nc, bool rawExec, string driver)
    {
        var taskConfig = new Dictionary<string, object>(StringComparer.Ordinal);
        List<NomadSecret>? secrets = null;
        var variables = job.Env.Keys.Concat(job.DiscoveredEnv.Keys).Concat(job.SecretEnv.Keys).ToHashSet(StringComparer.Ordinal);
        if (rawExec)
        {
            // The launcher deployify package puts in the artifact starts the app, whatever its
            // executable is called and whether or not the zip kept its executable bit.
            taskConfig["command"] = RawExecPackage.Shell;
            taskConfig["args"] = new List<string> { RawExecPackage.ScriptPath }
                .Concat(job.Args.Select(a => NomadInterpolation.Escape(a, variables, hostVariables: true))).ToList();
        }
        else
        {
            taskConfig["image"] = ImageReference.Format(job.Image!, job.ImageTag);
            if (job.UseHostNetwork)
            {
                taskConfig["network_mode"] = "host";
            }

            if (job.Entrypoint is not null)
            {
                taskConfig["entrypoint"] = new List<string> { NomadInterpolation.Escape(job.Entrypoint, variables) };
            }

            if (job.Args.Count > 0)
            {
                taskConfig["args"] = job.Args.Select(a => NomadInterpolation.Escape(a, variables)).ToList();
            }

            if (RegistryAuth(job.Image!, nc.RegistryUsername, nc.RegistryPassword, nc.RegistryServer, config.ContainerRegistry,
                    nc.RegistryAuth) is { } auth)
            {
                taskConfig["auth"] = auth;
                secrets = nc.RegistryAuth == RegistryAuthMode.Secret ? [RegistryCredentials.Secret(job.JobId, job.Name)] : null;
            }

            // With host networking the container shares the host's ports, so Docker port
            // mappings are neither needed nor allowed.
            if (job.Ports.Count > 0 && !job.UseHostNetwork)
            {
                taskConfig["ports"] = job.Ports.Select(p => p.Label).ToList();
            }
        }

        return new NomadTask
        {
            Name = job.Name,
            Driver = driver,
            Artifacts = rawExec && job.ArtifactUrl is not null
                ?
                [
                    new NomadTaskArtifact
                    {
                        GetterSource = job.ArtifactUrl,
                        RelativeDest = "local/",
                        // go-getter expects the archive format here; "true" is not a format and
                        // leaves the zip packed, so the binary is never found.
                        GetterOptions = job.ArtifactChecksum is { } checksum
                            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["archive"] = "zip", ["checksum"] = checksum }
                            : new Dictionary<string, string>(StringComparer.Ordinal) { ["archive"] = "zip" }
                    }
                ]
                : null,
            Config = taskConfig,
            Secrets = secrets,
            Env = job.Env.Count > 0 ? new Dictionary<string, string>(job.Env, StringComparer.Ordinal) : null,
            Templates = job.SecretEnv.Count > 0 || job.DiscoveredEnv.Count > 0
                ?
                [
                    ServiceDiscovery.Template(job.JobId, job.Name, job.DiscoveredEnv,
                        job.SecretEnv.ToDictionary(kv => kv.Key, kv => kv.Value.ToString(), StringComparer.Ordinal),
                        nc.ServiceProvider, job.StoppedServices)
                ]
                : null,
            VolumeMounts = rawExec ? null : NomadVolumes.Mounts(job.Volumes),
            Resources = NomadServiceSettings.Resources(job.Name, nc.Services, nc.DefaultCpu, nc.DefaultMemory)
        };
    }

    /// <summary>
    /// The Docker/Podman <c>auth</c> block for pulling <paramref name="image"/>, or null when no
    /// credentials are configured or the image isn't on the registry they are for. The password is
    /// a placeholder (see <see cref="NomadJobFile"/>).
    /// </summary>
    /// <remarks>
    /// The credentials belong to one registry: <paramref name="server"/> when it is set, otherwise
    /// the one Deployify pushes to (<paramref name="containerRegistry"/>), otherwise Docker Hub. Only
    /// images on that registry get them. Sending them anywhere else breaks the pull (Docker Hub turns
    /// down wrong credentials even for a public image such as Aspire's
    /// <c>docker.io/library/postgres</c>), and leaving them off a private image on that registry does too.
    /// </remarks>
    public static List<Dictionary<string, string>>? RegistryAuth(
        string image, string? username, string? passwordSource, string? server, string? containerRegistry,
        RegistryAuthMode mode = RegistryAuthMode.Secret)
    {
        if (mode == RegistryAuthMode.Client)
        {
            return null;
        }


        var password = Secrets.Resolve(passwordSource, "DEPLOYIFY_REGISTRY_PASSWORD");
        if (username is null || password is null)
        {
            return null;
        }

        var registry = RegistryHost(string.IsNullOrWhiteSpace(server) ? containerRegistry : server);
        if (!string.Equals(ImageRegistry(image), registry, StringComparison.Ordinal))
        {
            return null;
        }

        // A block in driver config is a list of objects in the API, as Nomad's own HCL parser writes it.
        return
        [
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["username"] = username,
                // Secret: read by the task when it pulls. JobSpec: a placeholder, filled in when the job is sent.
                ["password"] = mode == RegistryAuthMode.Secret ? RegistryCredentials.PasswordReference : NomadJobFile.RegistryPasswordPlaceholder,
                ["server_address"] = string.IsNullOrWhiteSpace(server)
                    ? registry == DockerHub ? "https://index.docker.io/v1/" : $"https://{registry}"
                    : server
            }
        ];
    }

    /// <summary>Docker Hub, as <see cref="ImageRegistry"/> and <see cref="RegistryHost"/> name it.</summary>
    internal const string DockerHub = "docker.io";

    /// <summary>
    /// The registry <paramref name="image"/> is pulled from, by Docker's rule: the first part of the
    /// name when it looks like a host (it has a dot or a port, or is <c>localhost</c>), otherwise
    /// Docker Hub. Lowercase, with Docker Hub's other names folded into <see cref="DockerHub"/>.
    /// </summary>
    internal static string ImageRegistry(string image)
    {
        var slash = image.IndexOf('/');
        return slash > 0 && IsHost(image[..slash]) ? Normalize(image[..slash]) : DockerHub;
    }

    /// <summary>
    /// The registry a setting names: <c>https://myregistry.azurecr.io</c>, <c>ghcr.io/owner</c>,
    /// <c>localhost:5000</c>, or a Docker Hub namespace such as <c>owner</c>. Docker Hub when empty.
    /// </summary>
    internal static string RegistryHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DockerHub;
        }

        var text = value.Trim();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        var host = (scheme >= 0 ? text[(scheme + 3)..] : text).Split('/')[0];
        return IsHost(host) ? Normalize(host) : DockerHub;
    }

    private static bool IsHost(string part)
        => part.Contains('.') || part.Contains(':') || part.Equals("localhost", StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string host)
        => host.ToLowerInvariant() is "index.docker.io" or "registry-1.docker.io" or "registry.hub.docker.com"
            ? DockerHub
            : host.ToLowerInvariant();

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// True when the resource's container gets dynamic host ports mapped to its container ports: a
    /// Docker or Podman task whose service is registered, so callers can look its ports up. Dapr
    /// sidecars reach their app on localhost, so a service with one keeps host networking. So does
    /// every service with <c>fixedPorts</c>.
    /// </summary>
    internal static bool UsesDynamicPorts(NomadTargetConfig nc, AspireResource resource)
        => nc.DeploymentMode == NomadDeploymentMode.Docker && nc.RegisterServices && !nc.FixedPorts && !resource.HasDaprSidecar;

    internal static NomadTargetConfig ReadConfig(EnvironmentConfig config)
        => config.TargetConfig.TryGetValue("nomad", out var raw) && raw is JsonElement el
            ? el.Deserialize<NomadTargetConfig>(TargetConfigJsonOptions.Default) ?? new NomadTargetConfig()
            : new NomadTargetConfig();

    /// <summary>Nomad port labels may only contain letters, digits and underscores.</summary>
    private static string SanitizeLabel(string label)
        => new(label.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>
    /// The entrypoint the AppHost gives a container (<c>WithEntrypoint</c>), or null for the image's. The
    /// Docker and Podman drivers replace the image's ENTRYPOINT with it and pass it the task's
    /// <c>args</c>, as Docker does.
    /// </summary>
    public static string? ReadEntrypoint(AspireResource resource)
        => resource.ExtensionData is { } ext && ext.TryGetValue("entrypoint", out var entrypoint) &&
           entrypoint.ValueKind == JsonValueKind.String && entrypoint.GetString() is { Length: > 0 } command
            ? command
            : null;

    private static IEnumerable<string> ReadArgs(AspireResource resource)
        => resource.ExtensionData is not null &&
            resource.ExtensionData.TryGetValue("args", out var args) &&
            args.ValueKind == JsonValueKind.Array
            ? args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)
            : [];
}
