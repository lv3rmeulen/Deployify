using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Converts an Aspire manifest into Nomad job files (the job API's JSON) that use Consul Connect
/// service mesh for all inter-service communication.
///
/// Key conventions:
/// - Every job uses a bridge network (required by Connect).
/// - Each service registers one port with Consul (its HTTP binding when it has one).
/// - Dependencies become upstreams of the Connect sidecar service, each bound to
///   an incrementing loopback port, and Aspire placeholders such as
///   <c>{api.bindings.http.url}</c> resolve to <c>http://localhost:&lt;upstream port&gt;</c>.
/// - Upstream addresses are also injected as <c>NOMAD_UPSTREAM_ADDR_&lt;NAME&gt;</c>.
/// - When <see cref="NomadConsulTargetConfig.EnableIngressGateway"/> is true, one extra
///   job runs a Consul ingress gateway with a listener per exposed HTTP service.
/// </summary>
public sealed class ConsulJobGenerator(ILogger<ConsulJobGenerator> logger)
{
    /// <summary>The services.<name> entries already warned about, so each warning shows once.</summary>
    private readonly HashSet<string> _warnedServices = new(StringComparer.Ordinal);

    /// <summary>Default name of the synthetic ingress gateway job (see <see cref="NomadConsulTargetConfig.IngressGatewayName"/>).</summary>
    public const string IngressJobName = "ingress-gateway";

    /// <summary>Nomad's default dynamic port range (client <c>min_dynamic_port</c> and <c>max_dynamic_port</c>).</summary>
    public const int MinDynamicPort = 20000, MaxDynamicPort = 32000;

    private static bool InDynamicPortRange(int port) => port is >= MinDynamicPort and <= MaxDynamicPort;

    // ── Model generation ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ConsulJob>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        NomadConsulTargetConfig consulCfg, CancellationToken ct = default)
    {
        // Read up front, so a typo fails even when no service has an HTTP endpoint to check.
        HealthCheckTypes.Parse(consulCfg.HealthCheckType);
        var names = new NomadJobNames(consulCfg.JobPrefix);
        var ports = ServicePorts.Assign(manifest, consulCfg.BasePort);
        // Each group has its own network namespace here; distinct ports still keep a sidecar off its app's port.
        var daprPorts = DaprSidecar.AssignPorts(manifest, config.Dapr, ports.Values);
        var daprFiles = daprPorts.Count > 0 ? DaprSidecar.Files(config.Dapr, config.StateDirectory) : DaprFiles.None;
        var jobs = new List<ConsulJob>();
        var unresolved = new HashSet<string>();
        var inDynamicRange = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);

            var job = new ConsulJob
            {
                Name = name,
                JobId = names.JobId(name),
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Count = overrides?.Count ?? 1,
                Dependencies = resource.References?.Select(r => r.Name)
                    .Where(d => manifest.Resources.TryGetValue(d, out var dep) && dep.IsDeployable)
                    .ToList() ?? [],
                IsProjectService = resource.IsProject,
                ExposeViaIngressGateway = consulCfg.EnableIngressGateway &&
                    resource.Bindings?.Values.Any(b => b is { IsHttp: true, IsExternal: true }) == true
            };

            job.Image = ServiceImage.For(name, resource, config);

            // Ports: the service's HTTP binding first, registered under the job's name; every other
            // binding is a Connect service of its own (see MeshServices).
            foreach (var (label, binding, mesh) in MeshServices(name, resource))
            {
                job.Ports.Add(new ConsulPort
                {
                    Label = SanitizeLabel(label),
                    ServiceName = names.JobId(mesh),
                    ContainerPort = ports[(name, label)],
                    Protocol = binding.IsHttp ? "http" : binding.Protocol ?? "tcp",
                    IsHttp = binding.IsHttp
                });
            }

            // Upstreams: one loopback listener per binding of each dependency, so a reference to
            // any of its bindings reaches that binding.
            // They share the group's network namespace with the app and its Dapr sidecar, so they
            // skip the ports those listen on.
            var taken = new HashSet<int>(job.Ports.Select(p => p.ContainerPort));
            if (resource.HasDaprSidecar && daprPorts.TryGetValue(name, out var dapr))
            {
                taken.UnionWith([dapr.Http, dapr.Grpc, dapr.Metrics]);
            }

            var localPort = consulCfg.UpstreamBasePort;
            var upstreamPorts = new Dictionary<(string Resource, string Binding), int>();
            foreach (var dep in job.Dependencies)
            {
                foreach (var (label, _, mesh) in MeshServices(dep, manifest.Resources[dep]))
                {
                    while (taken.Contains(localPort))
                    {
                        localPort++;
                    }

                    if (InDynamicPortRange(localPort))
                    {
                        inDynamicRange.Add(name);
                    }

                    job.Upstreams.Add(new ConsulUpstream { DestinationName = names.JobId(mesh), LocalBindPort = localPort });
                    // Named after the service, without a jobPrefix, so the app reads the same variable in every environment.
                    job.Env[$"NOMAD_UPSTREAM_ADDR_{mesh.ToUpperInvariant().Replace('-', '_')}"] = $"localhost:{localPort}";
                    upstreamPorts[(dep, label)] = localPort;
                    localPort++;
                }
            }

            // Placeholders: our own bindings are local; dependencies go through their upstream.
            var resolver = new PlaceholderResolver(manifest, ports, new EndpointStrategy
            {
                Host = _ => "localhost",
                Port = (res, binding, containerPort) =>
                    res != name && upstreamPorts.TryGetValue((res, binding), out var up) ? up : containerPort,
                // Envoy hands the upstream to the app as plain HTTP on loopback; mTLS is
                // handled by the mesh, so an https placeholder still becomes http://.
                Url = (res, binding, scheme, containerPort) =>
                    res != name && upstreamPorts.TryGetValue((res, binding), out var up)
                        ? $"{(scheme is "http" or "https" ? "http" : scheme)}://localhost:{up}"
                        : null
            }, ParameterResolution.For(config));

            // Secret values go to Nomad Variables; everything else stays in the job's env block.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            foreach (var (k, v) in env.Plain)
            {
                job.Env[k] = v;
            }

            foreach (var (k, v) in env.Secrets)
            {
                job.Env.Remove(k);
                job.SecretEnv[k] = v;
            }

            job.Entrypoint = JobGenerator.ReadEntrypoint(resource);
            var argsHaveSecret = false;
            foreach (var arg in ReadArgs(resource))
            {
                var resolved = await resolver.Expressions.ResolveAsync(arg, ct);
                job.Args.Add(resolved.ToString());
                argsHaveSecret |= resolved.IsSecret;
            }

            if (argsHaveSecret)
            {
                logger.LogWarning(
                    "An argument of {Service} contains a secret parameter; it is written into the job file. " +
                    "Pass it as an environment variable instead to keep it in Nomad Variables.", name);
            }

            unresolved.UnionWith(resolver.Unresolved);

            job.Volumes = [.. NomadVolumes.Read(name, resource, logger).Select(v => v with { Source = names.Volume(v.Source) })];
            NomadVolumes.WarnIfShared(name, job.Volumes, job.Count, logger);

            if (resource.HasDaprSidecar)
            {
                job.DaprEnabled = true;
                job.DaprAppId = resource.DaprAppId ?? name;
                job.DaprAppPort = job.Ports.FirstOrDefault(p => p.IsHttp)?.ContainerPort ?? resource.DaprAppPort;
                job.DaprPorts = daprPorts[name];
                job.DaprFiles = daprFiles;
                job.DaprVersion = config.Dapr.DaprVersion;
                // Tell the Dapr SDK in the app where its sidecar listens, unless the app says so itself.
                foreach (var (key, value) in DaprSidecar.AppEnv(job.DaprPorts))
                {
                    if (!job.Env.ContainsKey(key) && !job.SecretEnv.ContainsKey(key))
                    {
                        job.Env[key] = value;
                    }
                }
            }

            jobs.Add(job);
        }

        // One ingress gateway job for every exposed service.
        var exposed = jobs.Where(jj => jj is { ExposeViaIngressGateway: true, Ports.Count: > 0 }).ToList();
        if (exposed.Count > 0)
        {
            var gateway = string.IsNullOrWhiteSpace(consulCfg.IngressGatewayName) ? IngressJobName : consulCfg.IngressGatewayName;
            jobs.Add(new ConsulJob
            {
                Name = gateway,
                JobId = names.JobId(gateway),
                IsIngressGateway = true,
                IngressListeners =
                [
                    .. exposed
                        .Select(j => new IngressListener { ServiceName = j.JobId, Port = j.Ports[0].ContainerPort })
                ]
            });
        }

        if (inDynamicRange.Count > 0)
        {
            logger.LogWarning(
                "The upstream ports of {Services} are in Nomad's default dynamic port range ({Min}–{Max}). " +
                "A Connect sidecar listens on a port from that range inside the same network namespace, so an " +
                "upstream on that port fails to start. Set upstreamBasePort lower, unless your Nomad clients' " +
                "min_dynamic_port and max_dynamic_port leave these ports out.",
                string.Join(", ", inDynamicRange), MinDynamicPort, MaxDynamicPort);
        }

        foreach (var placeholder in unresolved)
        {
            logger.LogWarning(
                "Could not resolve {Placeholder}; it is passed to the job unchanged. " +
                "Set the value with a serviceOverrides env entry.", placeholder);
        }

        NomadServiceSettings.WarnUnknown(consulCfg.Services, jobs.Select(j => j.Name), _warnedServices, logger);
        return jobs;
    }

    /// <summary>Writes <c>{job}.nomad.json</c> to <paramref name="outputDirectory"/> and returns its path.</summary>
    public async Task<string> WriteJobAsync(
        ConsulJob job,
        EnvironmentConfig config,
        NomadConsulTargetConfig consulCfg,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var filePath = await NomadJobFile.WriteAsync(BuildJob(job, config, consulCfg), outputDirectory, ct);
        job.JobFilePath = filePath;
        logger.LogDebug("Written Consul Connect job to '{FilePath}'.", filePath);
        return filePath;
    }

    // ── Job spec ──────────────────────────────────────────────────────────────

    internal static NomadApiJob BuildJob(ConsulJob job, EnvironmentConfig config, NomadConsulTargetConfig cfg)
    {
        var driver = config.ContainerRuntime == ContainerRuntime.Podman ? "podman" : "docker";
        return new NomadApiJob
        {
            Id = job.JobId,
            Name = job.JobId,
            Namespace = cfg.NomadNamespace,
            Datacenters = [.. cfg.Datacenters],
            Meta = new NomadJobNames(cfg.JobPrefix).Meta(),
            TaskGroups = [job.IsIngressGateway ? IngressGatewayGroup(job) : ServiceGroup(job, config, cfg, driver)]
        };
    }

    private static NomadTaskGroup ServiceGroup(
        ConsulJob job, EnvironmentConfig config, NomadConsulTargetConfig cfg, string driver)
    {
        var tasks = new List<NomadTask> { MainTask(job, config, cfg, driver) };

        // Dapr sidecar task (bridge network: reaches the app on localhost).
        if (job.DaprEnabled)
        {
            tasks.Add(DaprSidecar.Task(job.Name, job.DaprAppId, job.DaprAppPort, job.DaprPorts,
                job.DaprVersion, config.Dapr, job.DaprFiles, driver, hostNetwork: false,
                NomadServiceSettings.DaprResources(job.Name, cfg.Services, cfg.DefaultDaprCpu, cfg.DefaultDaprMemory)));
        }

        return new NomadTaskGroup
        {
            Name = job.Name,
            Count = job.Count,
            Update = JobGenerator.UpdateStrategy(cfg.AutoRevert, RolloutStrategies.For(config, job.Name), job.Count, cfg.Update),
            // Bridge mode is required for Connect. The app's ports are not mapped to the host: the
            // only way in is the Connect sidecar, so mTLS and intentions always apply. Envoy reaches
            // the app on localhost inside the allocation's network namespace.
            Networks = [new NomadNetwork { Mode = "bridge" }],
            Volumes = NomadVolumes.Group(job.Volumes),
            // Consul service + Connect sidecar (one per service).
            // The job's own service carries the check and the upstreams; each further binding is a
            // Connect service of its own, with its own sidecar, so callers can reach it.
            Services = job.Ports.Count > 0 || job.Upstreams.Count > 0
                ?
                [
                    Service(job, cfg, RolloutStrategies.For(config, job.Name).IsProgressive),
                    .. job.Ports.Skip(1).Select(p => BindingService(p, RolloutStrategies.For(config, job.Name).IsProgressive))
                ]
                : null,
            Tasks = tasks
        };
    }

    private static NomadService Service(ConsulJob job, NomadConsulTargetConfig cfg, bool canaryTags = false)
    {
        NomadServiceCheck? check = null;
        if (cfg.RegisterServices && job.Ports.Count > 0)
        {
            var servicePort = job.Ports[0];
            var checkType = !servicePort.IsHttp ? "tcp" : HealthCheckTypes.Parse(cfg.HealthCheckType);
            if (checkType != "none")
            {
                var http = checkType == "http";
                check = new NomadServiceCheck
                {
                    Type = http ? "http" : "tcp",
                    Path = http ? cfg.HealthCheckPath : null,
                    // An HTTP check is routed through the sidecar so it works in bridge mode. A TCP
                    // check connects to the allocation's own address, which only its node reaches:
                    // no port is mapped to the host for it.
                    Expose = http,
                    AddressMode = http ? null : "alloc",
                    PortLabel = http ? null : servicePort.ContainerPort.ToString(CultureInfo.InvariantCulture),
                    Interval = NomadDuration.Parse(cfg.HealthCheckInterval),
                    Timeout = NomadDuration.Parse(cfg.HealthCheckTimeout),
                    CheckRestart = JobGenerator.CheckRestart()
                };
            }
        }

        return new NomadService
        {
            Name = job.JobId,
            // Connect proxies to the container port, so register the number itself.
            PortLabel = job.Ports.Count > 0 ? job.Ports[0].ContainerPort.ToString(CultureInfo.InvariantCulture) : null,
            Checks = check is null ? null : [check],
            CanaryTags = canaryTags ? [JobGenerator.CanaryTag] : null,
            Connect = new NomadConsulConnect
            {
                SidecarService = new NomadSidecarService
                {
                    Proxy = job.Upstreams.Count > 0
                        ? new NomadConsulProxy
                        {
                            Upstreams =
                            [
                                .. job.Upstreams.Select(u => new NomadConsulUpstream
                                {
                                    DestinationName = u.DestinationName,
                                    LocalBindPort = u.LocalBindPort
                                })
                            ]
                        }
                        : null
                }
            }
        };
    }

    /// <summary>A further binding's Connect service: its container port behind a sidecar of its own, no check.</summary>
    private static NomadService BindingService(ConsulPort port, bool canaryTags) => new()
    {
        Name = port.ServiceName,
        PortLabel = port.ContainerPort.ToString(CultureInfo.InvariantCulture),
        CanaryTags = canaryTags ? [JobGenerator.CanaryTag] : null,
        Connect = new NomadConsulConnect { SidecarService = new NomadSidecarService() }
    };

    private static NomadTask MainTask(ConsulJob job, EnvironmentConfig config, NomadConsulTargetConfig cfg, string driver)
    {
        var taskConfig = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["image"] = ImageReference.Format(job.Image!, job.ImageTag)
        };
        var variables = job.Env.Keys.Concat(job.SecretEnv.Keys).ToHashSet(StringComparer.Ordinal);
        if (job.Entrypoint is not null)
        {
            taskConfig["entrypoint"] = new List<string> { NomadInterpolation.Escape(job.Entrypoint, variables) };
        }

        if (job.Args.Count > 0)
        {
            taskConfig["args"] = job.Args.Select(a => NomadInterpolation.Escape(a, variables)).ToList();
        }

        List<NomadSecret>? secrets = null;
        if (JobGenerator.RegistryAuth(job.Image!, cfg.RegistryUsername, cfg.RegistryPassword, cfg.RegistryServer,
                config.ContainerRegistry, cfg.RegistryAuth) is { } auth)
        {
            taskConfig["auth"] = auth;
            secrets = cfg.RegistryAuth == RegistryAuthMode.Secret ? [RegistryCredentials.Secret(job.JobId, job.Name)] : null;
        }

        return new NomadTask
        {
            Name = job.Name,
            Driver = driver,
            Secrets = secrets,
            Config = taskConfig,
            Env = job.Env.Count > 0 ? new Dictionary<string, string>(job.Env, StringComparer.Ordinal) : null,
            Templates = job.SecretEnv.Count > 0 ? [NomadVariables.Template(job.JobId, job.SecretEnv.Keys)] : null,
            VolumeMounts = NomadVolumes.Mounts(job.Volumes),
            Resources = NomadServiceSettings.Resources(job.Name, cfg.Services, cfg.DefaultCpu, cfg.DefaultMemory)
        };
    }

    /// <summary>
    /// The ingress gateway group: one static host port and one TCP listener per exposed
    /// service. TCP listeners work without extra Consul service-defaults entries.
    /// </summary>
    private static NomadTaskGroup IngressGatewayGroup(ConsulJob job) => new()
    {
        Name = job.Name,
        Count = job.Count,
        Networks =
        [
            new NomadNetwork
            {
                Mode = "bridge",
                ReservedPorts =
                [
                    .. job.IngressListeners.Select(l => new NomadNetworkPort
                    {
                        Label = $"inbound_{SanitizeLabel(l.ServiceName)}", Value = l.Port, To = l.Port
                    })
                ]
            }
        ],
        Services =
        [
            new NomadService
            {
                Name = job.JobId,
                PortLabel = job.IngressListeners[0].Port.ToString(CultureInfo.InvariantCulture),
                Connect = new NomadConsulConnect
                {
                    Gateway = new NomadConsulGateway
                    {
                        Proxy = new NomadConsulGatewayProxy(),
                        Ingress = new NomadConsulIngressConfig
                        {
                            Listeners =
                            [
                                .. job.IngressListeners.Select(l => new NomadConsulIngressListener
                                {
                                    Port = l.Port,
                                    Protocol = "tcp",
                                    Services = [new NomadConsulIngressService { Name = l.ServiceName }]
                                })
                            ]
                        }
                    }
                }
            }
        ]
    };

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The Connect services a resource registers, one per binding: its HTTP binding (or its first)
    /// under the resource's own name, every other one as <c>{name}-{binding}</c>, so a caller can
    /// reach each binding through an upstream of its own.
    /// </summary>
    internal static IEnumerable<(string Label, AspireBinding Binding, string Service)> MeshServices(string name, AspireResource resource)
        => (resource.Bindings ?? [])
            .OrderBy(b => b.Value.IsHttp ? 0 : 1)
            .Select((b, i) => (b.Key, b.Value, i == 0 ? name : $"{name}-{ServiceNamePart(b.Key)}"));

    /// <summary>Consul service names keep lowercase letters, digits and '-'.</summary>
    private static string ServiceNamePart(string label)
        => new(label.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());

    private static string SanitizeLabel(string label)
        => new(label.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    private static IEnumerable<string> ReadArgs(AspireResource resource)
        => resource.ExtensionData is not null &&
            resource.ExtensionData.TryGetValue("args", out var args) &&
            args.ValueKind == JsonValueKind.Array
            ? args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!)
            : [];
}
