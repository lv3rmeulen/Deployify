using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Deployify.Core.SecretBackends.Vault;
using Deployify.Target.Kubernetes.Manifests;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Generates Kubernetes YAML manifests from Aspire resources.
/// One namespace per service. Generates: Namespace, ConfigMap, Deployment, Service, Ingress or Route,
/// and a PersistentVolumeClaim per volume.
/// </summary>
/// <param name="logger">Where warnings go, such as about bind mounts that are left out.</param>
public sealed class KubernetesManifestGenerator(Microsoft.Extensions.Logging.ILogger? logger = null)
{
    /// <summary>Env var pointing at the file the Vault agent renders.</summary>
    public const string SecretsFileVariable = "DEPLOYIFY_SECRETS_FILE";

    /// <summary>The warnings already given, since a run generates more than once.</summary>
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<KubernetesServiceManifest>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        KubernetesTargetConfig kubernetesConfig, CancellationToken ct = default)
    {
        // Read up front, so a typo fails even for an app with no service to probe.
        var healthCheckType = HealthCheckTypes.Parse(kubernetesConfig.HealthCheckType);
        CheckGateway(kubernetesConfig);
        foreach (var (name, path) in new[] { ("healthCheckPath", kubernetesConfig.HealthCheckPath), ("healthCheckLivenessPath", kubernetesConfig.HealthCheckLivenessPath) })
        {
            if (path is not null && !path.StartsWith('/'))
            {
                throw new FormatException($"{name} must start with '/', not '{path}'.");
            }
        }

        KubernetesNames.Check(config, kubernetesConfig, manifest.Resources.Where(r => r.Value.IsDeployable).Select(r => r.Key),
            [.. manifest.Resources.Where(r => r.Value.IsDeployable && r.Value.Bindings?.Any(b => b.Value.IsHttp && b.Value.IsExternal) == true)
                .Select(r => r.Key)]);

        var results = new List<KubernetesServiceManifest>();
        var ports = ServicePorts.Assign(manifest, kubernetesConfig.BasePort);

        // Every service lives in its own namespace, so peers are addressed as
        // <service>.<namespace> — a bare service name only resolves inside one namespace.
        var resolver = new PlaceholderResolver(manifest, ports, new EndpointStrategy
        {
            Host = res => $"{res}.{NamespaceFor(kubernetesConfig, res)}"
        }, ParameterResolution.For(config));

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            // The KubernetesSecret backend keeps every generated password in {prefix}-system: a service
            // there would label it as its own, and destroying the service would delete them.
            if (config.Secrets.Backend == SecretBackendType.KubernetesSecret && !kubernetesConfig.SharedNamespace &&
                NamespaceFor(kubernetesConfig, name) == KubernetesDeploymentTarget.SecretsNamespace(kubernetesConfig))
            {
                throw new InvalidOperationException(
                    $"'{name}' would deploy to namespace {NamespaceFor(kubernetesConfig, name)}, which holds the generated parameter " +
                    "values of the KubernetesSecret backend. Rename the resource in the AppHost.");
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);
            var volumes = ReadVolumes(name, resource, kubernetesConfig);

            var svc = new KubernetesServiceManifest
            {
                ServiceName = name,
                Namespace = NamespaceFor(kubernetesConfig, name),
                SharedNamespace = kubernetesConfig.SharedNamespace,
                EnvironmentName = KubernetesSharedNamespace.EnvironmentOf(kubernetesConfig),
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Replicas = Replicas(name, overrides?.Count, ResourceReplicas.Read(resource), kubernetesConfig.DefaultReplicas, volumes),
                Volumes = volumes,
                CpuRequest = kubernetesConfig.CpuRequest,
                CpuLimit = kubernetesConfig.CpuLimit,
                MemoryRequest = kubernetesConfig.MemoryRequest,
                MemoryLimit = kubernetesConfig.MemoryLimit,
                IngressClassName = kubernetesConfig.IngressClassName,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? [],
                HealthCheckType = healthCheckType,
                HealthCheckPath = kubernetesConfig.HealthCheckPath,
                HealthCheckLivenessPath = kubernetesConfig.HealthCheckLivenessPath,
                Image = ServiceImage.For(name, resource, config)
            };

            ApplyImagePullSecrets(svc, config, kubernetesConfig);

            if (AspireCustomizations.Has(resource, AspireCustomizations.Kubernetes) && _warned.Add($"customized:{name}"))
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    "{Service} is customized with {Method} in the AppHost, which only Aspire's own Kubernetes deployment applies. Deployify leaves " +
                    "it out; use WithDeployifyKubernetes in the AppHost or kubernetes.services instead.", name, AspireCustomizations.Kubernetes);
            }

            // Values that contain a secret parameter are kept apart and stored the target's own way.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            svc.Env = env.Plain;
            svc.SecretEnv = env.Secrets;
            var secretArgs = await ApplyCommandAsync(svc, resource, resolver, ct);
            ApplySecretSettings(svc, config, kubernetesConfig, resource);
            if (secretArgs && svc.UsesVaultAgent)
            {
                // The agent writes secrets into a file, not env vars, so $(NAME) would stay as it is.
                throw new InvalidOperationException(
                    $"An argument of '{name}' holds a secret, which the Vault backend can't pass to a project's command line. " +
                    "Read it from configuration instead.");
            }

            var portsByEndpoint = new Dictionary<string, KubernetesPort>(StringComparer.Ordinal);
            if (resource.Bindings is not null)
            {
                var portNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (label, binding) in resource.Bindings)
                {
                    var port = new KubernetesPort
                    {
                        Name = KubernetesNames.PortName(label, portNames),
                        ContainerPort = ports[(name, label)],
                        Protocol = binding.Protocol?.ToUpperInvariant() == "UDP" ? "UDP" : "TCP",
                        IsHttp = binding.IsHttp,
                        IsExternal = binding.IsExternal,
                        Scheme = binding.Scheme
                    };
                    svc.Ports.Add(port);
                    portsByEndpoint[label] = port;
                }
            }

            svc.Probes = KubernetesProbes.For(name, resource, portsByEndpoint);

            await ApplySettingsAsync(svc, resource, kubernetesConfig, overrides?.Count, resolver, ct);

            // Ingress — only for an external HTTP binding when a base domain is configured, or the service has hosts of its own
            var externalHttp = resource.Bindings?.Any(b => b.Value.IsHttp && b.Value.IsExternal) == true;
            if (kubernetesConfig.Routes is { Enabled: true } routes)
            {
                // A Route needs no domain: OpenShift assigns a host under the cluster's apps domain.
                if (externalHttp)
                {
                    var domain = string.IsNullOrWhiteSpace(routes.BaseDomain) ? kubernetesConfig.IngressBaseDomain : routes.BaseDomain.Trim();
                    svc.HasRoute = true;
                    svc.Hosts = Hosts(svc, kubernetesConfig, domain);
                    svc.RouteHost = svc.Hosts.FirstOrDefault()?.Host;
                    // routes.services.{name} wins over routes, setting by setting.
                    var own = routes.For(name);
                    var terminationSetting = own?.Termination is not null ? $"routes.services.{name}.termination" : "routes.termination";
                    var policySetting = own?.InsecureEdgeTerminationPolicy is not null
                        ? $"routes.services.{name}.insecureEdgeTerminationPolicy"
                        : "routes.insecureEdgeTerminationPolicy";
                    svc.RouteTermination = RouteTermination(own?.Termination ?? routes.Termination, terminationSetting);
                    svc.RouteInsecurePolicy = RouteInsecurePolicy(own?.InsecureEdgeTerminationPolicy ?? routes.InsecureEdgeTerminationPolicy, policySetting);
                    svc.RouteCanaryWeights = routes.CanaryWeights;
                    if (svc.RouteTermination == "passthrough" && svc.RouteInsecurePolicy == "Allow")
                    {
                        // OpenShift refuses it: the router can't serve plain HTTP for a host whose TLS it never sees.
                        throw new InvalidOperationException(
                            $"'{name}' has a passthrough Route, which can't allow plain HTTP: set {policySetting} to " +
                            "'Redirect' or 'None'.");
                    }

                    ApplyRouteTls(svc, resource, terminationSetting);
                    CheckRouteHosts(svc);
                }
            }
            else if (externalHttp && (kubernetesConfig.GenerateIngress || kubernetesConfig.Gateway is not null))
            {
                svc.Hosts = Hosts(svc, kubernetesConfig, kubernetesConfig.IngressBaseDomain);
                if (svc.Hosts.Count > 0 && kubernetesConfig.Gateway is { } gateway)
                {
                    svc.Gateway = gateway;
                }
                else if (svc.Hosts.Count > 0)
                {
                    svc.HasIngress = true;
                    svc.IngressHost = OwnHosts(svc) is null ? svc.Hosts[0].Host : null;
                    ApplyIngressSettings(svc, kubernetesConfig);
                }
            }

            if (OwnHosts(svc) is not null && !externalHttp)
            {
                throw KubernetesServiceSettings.Invalid(name, "have hosts, but the service has no external HTTP endpoint. Mark one external in the " +
                                                              "AppHost (WithExternalHttpEndpoints).");
            }

            if (OwnHosts(svc) is not null && svc.Hosts.Count == 0 && _warned.Add($"hosts:{name}"))
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    "{Service} has hosts of its own, but isn't served at them: {Reason}", name,
                    kubernetesConfig.GenerateIngress || kubernetesConfig.Gateway is not null
                        ? "this environment has an ingressHostSuffix, and no ingressBaseDomain to put its own version of them under."
                        : "kubernetes.generateIngress is false.");
            }

            svc.RestrictedPodSecurity = kubernetesConfig.RestrictedPodSecurity == true;
            svc.SccAssignsUser = svc.RestrictedPodSecurity && kubernetesConfig.OnOpenShift;
            if (svc.RestrictedPodSecurity && svc.Ports.Where(p => p.ContainerPort is > 0 and < 1024).Select(p => p.ContainerPort)
                    .DefaultIfEmpty().Min() is > 0 and var lowest)
            {
                svc.UnprivilegedPortStart = lowest;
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
            }

            results.Add(svc);
        }

        KubernetesHosts.CheckConflicts(results);

        foreach (var listed in (kubernetesConfig.Services?.Keys ?? Enumerable.Empty<string>()).Where(s =>
                     !manifest.Resources.Keys.Contains(s, StringComparer.OrdinalIgnoreCase) && _warned.Add($"services:{s}")))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                "kubernetes.services lists '{Service}', which isn't in the AppHost. Its settings are not used.", listed);
        }

        if (kubernetesConfig.Routes is { Enabled: true } routeConfig)
        {
            foreach (var listed in (routeConfig.Services?.Keys ?? Enumerable.Empty<string>()).Where(s =>
                         !results.Any(r => r.HasRoute && string.Equals(r.ServiceName, s, StringComparison.OrdinalIgnoreCase))))
            {
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                    "routes.services lists '{Service}', which gets no Route: it isn't in the AppHost, or has no external " +
                    "HTTP endpoint. Its settings are not used.", listed);
            }
        }

        Unresolved = [.. resolver.Unresolved];
        return results;
    }

    /// <summary>
    /// The service's own settings: the AppHost's (<c>WithDeployifyKubernetes</c>), then the environment's
    /// (<c>kubernetes.services</c>), each over what is there already.
    /// </summary>
    private static async Task ApplySettingsAsync(
        KubernetesServiceManifest svc, AspireResource resource, KubernetesTargetConfig config, int? count, PlaceholderResolver resolver,
        CancellationToken ct)
    {
        var appHost = KubernetesServiceSettings.FromManifest(resource);
        var environment = config.Services?.FirstOrDefault(s => string.Equals(s.Key, svc.ServiceName, StringComparison.OrdinalIgnoreCase)).Value;
        foreach (var given in new[] { appHost, environment }.OfType<KubernetesServiceSettings>())
        {
            var settings = given.Normalized();
            settings.Check(svc);
            await settings.ResolveAsync(async text =>
            {
                var value = await resolver.Expressions.ResolveAsync(text, ct);
                return value.IsSecret
                    ? throw KubernetesServiceSettings.Invalid(svc.ServiceName, $"hold the secret {text}, which anyone who can read the Deployment could " +
                        "read. Give it to the service as an environment variable, which is kept as a secret.")
                    : value.ToString();
            });
            settings.ApplyResources(svc);
            svc.Settings.Add(settings);
        }

        svc.Autoscaler = KubernetesAutoscaling.Resolve(svc, appHost?.Autoscaling, environment?.Autoscaling, count);
        svc.Replicas = svc.Autoscaler?.MinReplicas ?? svc.Replicas;
    }

    private static void CheckGateway(KubernetesTargetConfig config)
    {
        if (config.Gateway is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(config.Gateway.Name))
        {
            throw new InvalidOperationException("kubernetes.gateway needs the name of the Gateway the services' HTTPRoutes attach to.");
        }

        if (config.Routes is { Enabled: true })
        {
            throw new InvalidOperationException(
                "kubernetes.gateway and OpenShift Routes are both on, and a service is exposed through one of them. Remove kubernetes.gateway, " +
                "or set routes.enabled to false.");
        }
    }

    /// <summary>The hosts the service has of its own, the environment's before the AppHost's, or null when it has none.</summary>
    private static List<KubernetesHost>? OwnHosts(KubernetesServiceManifest svc)
        => svc.Settings.Select(s => s.Hosts).LastOrDefault(h => h is not null) is { Count: > 0 } own ? own : null;

    /// <summary>Where the service is served: its own hosts, or the one made up from its name when there is a domain for it.</summary>
    private static IReadOnlyList<KubernetesHost> Hosts(KubernetesServiceManifest svc, KubernetesTargetConfig config, string? domain)
        => OwnHosts(svc) is { } own ? KubernetesHosts.Resolve(svc.ServiceName, own, config.IngressHostSuffix, domain)
            : string.IsNullOrWhiteSpace(domain) ? []
            : [new KubernetesHost { Host = $"{HostLabel(config, svc.ServiceName)}.{domain}" }];

    /// <summary>What a Route can't do that an Ingress can: it has one host, and with passthrough no path, which the router can't see.</summary>
    private static void CheckRouteHosts(KubernetesServiceManifest svc)
    {
        if (svc.Hosts.Count > 1)
        {
            throw KubernetesServiceSettings.Invalid(svc.ServiceName, $"have {svc.Hosts.Count} hosts or paths ({string.Join(", ", svc.Hosts)}), and an " +
                "OpenShift Route has one. Give this environment one in kubernetes.services, or set routes.enabled to false to use an Ingress.");
        }

        if (svc.Hosts.Any(h => h.Host.StartsWith('*')))
        {
            throw KubernetesServiceSettings.Invalid(svc.ServiceName, $"have the host {svc.Hosts[0].Host}, and Deployify's OpenShift Routes don't take a " +
                "wildcard.");
        }

        if (svc.RouteTermination == "passthrough" && svc.Hosts.Any(h => h.Path != "/"))
        {
            throw KubernetesServiceSettings.Invalid(svc.ServiceName, $"have the path {svc.Hosts[0].Path}, but its Route is passthrough: the router " +
                "can't read the path of a request it doesn't decrypt.");
        }
    }

    /// <summary>
    /// The Ingress's annotations and TLS from ingressAnnotations and ingressTls. With a ClusterIssuer,
    /// cert-manager's annotation makes it get the host a certificate and keep it in the Secret.
    /// </summary>
    private static void ApplyIngressSettings(KubernetesServiceManifest svc, KubernetesTargetConfig config)
    {
        svc.IngressAnnotations = new Dictionary<string, string>(config.IngressAnnotations ?? [], StringComparer.Ordinal);
        foreach (var (key, value) in svc.Settings.SelectMany(s => s.IngressAnnotations))
        {
            svc.IngressAnnotations[key] = value;
        }

        if (config.IngressTls is not { } tls)
        {
            return;
        }

        var issuer = string.IsNullOrWhiteSpace(tls.ClusterIssuer) ? null : tls.ClusterIssuer.Trim();
        var secret = string.IsNullOrWhiteSpace(tls.SecretName) ? null : tls.SecretName.Trim();
        if (issuer is null && secret is null)
        {
            throw new InvalidOperationException(
                "kubernetes.ingressTls needs clusterIssuer (cert-manager gets the certificates) or secretName (a certificate you provide).");
        }

        if (issuer is not null)
        {
            svc.IngressAnnotations["cert-manager.io/cluster-issuer"] = issuer;
        }

        svc.IngressTlsSecretName = secret ?? $"{svc.ServiceName}-tls";
    }

    /// <summary>Env var that holds argument <paramref name="index"/> of a service's args when it holds a secret.</summary>
    public static string SecretArgVariable(int index) => $"DEPLOYIFY_ARG_{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The container's command (the AppHost's entrypoint) and args, which replace the image's
    /// ENTRYPOINT and CMD as they do under Docker. Every <c>$</c> is doubled, since Kubernetes reads
    /// <c>$(NAME)</c> in an argument as an env var; a shell's <c>$VAR</c> and <c>$(cmd)</c> reach the
    /// shell unchanged. An argument that holds a secret goes into an env var of its own, kept like
    /// the other secrets, and the argument becomes <c>$(DEPLOYIFY_ARG_n)</c>, so no secret is written
    /// into the Deployment. Returns true when an argument holds a secret.
    /// </summary>
    private static async Task<bool> ApplyCommandAsync(
        KubernetesServiceManifest svc, AspireResource resource, PlaceholderResolver resolver, CancellationToken ct)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return false;
        }

        if (ext.TryGetValue("entrypoint", out var entrypoint) && entrypoint.ValueKind == System.Text.Json.JsonValueKind.String &&
            entrypoint.GetString() is { Length: > 0 } command)
        {
            svc.Command = [KubernetesSecretEnv.Escape(command)];
        }

        if (!ext.TryGetValue("args", out var args) || args.ValueKind != System.Text.Json.JsonValueKind.Array || args.GetArrayLength() == 0)
        {
            return false;
        }

        var secret = false;
        svc.Args = [];
        foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == System.Text.Json.JsonValueKind.String))
        {
            var value = await resolver.Expressions.ResolveAsync(arg.GetString()!, ct);
            if (!value.IsSecret)
            {
                svc.Args.Add(KubernetesSecretEnv.Escape(value.ToString()));
                continue;
            }

            var variable = SecretArgVariable(svc.Args.Count);
            while (svc.Env.ContainsKey(variable) || svc.SecretEnv.ContainsKey(variable))
            {
                variable += "_";
            }

            svc.SecretEnv[variable] = value;
            svc.Args.Add($"$({variable})");
            secret = true;
        }

        return secret;
    }

    /// <summary>
    /// The resource's volumes (<c>WithVolume</c>, <c>WithDataVolume</c>), each to be a PersistentVolumeClaim.
    /// Bind mounts name files on the machine that ran the AppHost, which the cluster's nodes don't
    /// have, so they are left out with a warning.
    /// </summary>
    internal List<KubernetesVolume> ReadVolumes(string service, AspireResource resource, KubernetesTargetConfig config)
    {
        if (resource.ExtensionData is not { } ext)
        {
            return [];
        }

        if (ext.TryGetValue("bindMounts", out var binds) && binds.ValueKind == System.Text.Json.JsonValueKind.Array &&
            binds.GetArrayLength() > 0)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                "{Service} has bind mounts, which name files on this machine that the cluster's nodes don't have; they are " +
                "left out. Use a volume, or put the files in the image.", service);
        }

        if (!ext.TryGetValue("volumes", out var list) || list.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return [];
        }

        var volumes = new List<KubernetesVolume>();
        var claims = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var v in list.EnumerateArray().Where(v => v.ValueKind == System.Text.Json.JsonValueKind.Object))
        {
            index++;
            var target = v.TryGetProperty("target", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;
            if (string.IsNullOrWhiteSpace(target))
            {
                throw new InvalidOperationException($"Volume {index} of '{service}' has no target path, so it can't be mounted.");
            }

            // An unnamed volume still gets a stable name, so its data survives a redeploy.
            var name = v.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String &&
                       n.GetString() is { Length: > 0 } named
                ? named
                : $"{service}-volume-{index.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            var claim = ClaimName(name);
            for (var i = 2; !claims.Add(claim); i++)
            {
                claim = ClaimName($"{name}-{i.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            }

            volumes.Add(new KubernetesVolume(name, claim, target,
                v.TryGetProperty("readOnly", out var ro) && ro.ValueKind == System.Text.Json.JsonValueKind.True,
                config.VolumeSize(name), config.VolumeStorageClass(name)));
        }

        return volumes;
    }

    /// <summary>
    /// The service's replicas: its count, or the AppHost's, or the default, except that a service with a
    /// writable volume gets one unless its count says otherwise, and its count can't be more than one.
    /// </summary>
    private int Replicas(string service, int? count, int? appHost, int defaultReplicas, IReadOnlyList<KubernetesVolume> volumes)
    {
        var writable = volumes.Where(v => !v.ReadOnly).Select(v => v.Name).ToList();
        if (writable.Count == 0)
        {
            return count ?? appHost ?? defaultReplicas;
        }

        if (count > 1)
        {
            throw new InvalidOperationException(
                $"'{service}' has a volume ({string.Join(", ", writable)}) and a count of {count}: its pods would share the " +
                "volume's files, which a database doesn't survive, and a ReadWriteOnce claim is only mounted on one node. " +
                $"Set serviceOverrides.{service}.count to 1.");
        }

        if (count is null && appHost > 1 && _warned.Add($"replicas:{service}"))
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                "{Service} runs one pod, not the {Replicas} replicas of the AppHost: it has a volume ({Volumes}), which only one pod can use.",
                service, appHost, string.Join(", ", writable));
        }

        return count ?? Math.Min(appHost ?? 1, 1);
    }

    /// <summary>
    /// A volume's claim name: a DNS label (lowercase letters, digits and '-', at most 63 characters),
    /// since it also names the pod's volume. A name that has to be shortened ends in a hash of the
    /// whole name, so two long names don't become the same claim.
    /// </summary>
    internal static string ClaimName(string volume)
    {
        var label = DnsLabel(volume);
        if (label.Length <= 63)
        {
            return label;
        }

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(volume)))[..8].ToLowerInvariant();
        return $"{label[..54].TrimEnd('-')}-{hash}";
    }

    private static string DnsLabel(string name) => Deployify.Core.State.EnvironmentScopedSettings.NamespaceLabel(name);

    /// <summary>
    /// The pod's <c>imagePullSecrets</c>: the configured ones, plus the registry Secret Deployify
    /// maintains when registryCredentials is set.
    /// </summary>
    private static void ApplyImagePullSecrets(KubernetesServiceManifest svc, EnvironmentConfig config, KubernetesTargetConfig kubernetesConfig)
    {
        var names = new List<string>();
        foreach (var name in kubernetesConfig.ImagePullSecrets)
        {
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name.Trim(), StringComparer.Ordinal))
            {
                names.Add(name.Trim());
            }
        }

        if (kubernetesConfig.RegistryCredentials is { } registry)
        {
            var server = string.IsNullOrWhiteSpace(registry.Server) ? RegistryHost(config.ContainerRegistry) : registry.Server.Trim();
            if (server is null)
            {
                throw new InvalidOperationException(
                    "kubernetes.registryCredentials needs a server: set registryCredentials.server, or containerRegistry.");
            }

            var secretName = string.IsNullOrWhiteSpace(registry.SecretName) ? "deployify-registry" : registry.SecretName.Trim();
            svc.RegistrySecret = new RegistryPullSecret(secretName, server, registry.Username, registry.Password);
            if (!names.Contains(secretName, StringComparer.Ordinal))
            {
                names.Add(secretName);
            }
        }

        svc.ImagePullSecrets = names;
    }

    private static readonly string[] s_terminations = ["edge", "passthrough", "reencrypt", "none"];
    private static readonly string[] s_insecurePolicies = ["Redirect", "Allow", "None"];

    /// <summary>routes.termination, checked: edge, passthrough, reencrypt or none.</summary>
    internal static string RouteTermination(string? value, string setting = "routes.termination")
    {
        var termination = string.IsNullOrWhiteSpace(value) ? "edge" : value.Trim().ToLowerInvariant();
        return s_terminations.Contains(termination)
            ? termination
            : throw new InvalidOperationException(
                $"{setting} '{value}' is not valid: use {string.Join(", ", s_terminations)}.");
    }

    /// <summary>Where a pod finds the certificate OpenShift's service CA issued its Service (tls.crt, tls.key).</summary>
    public const string ServingCertificatePath = "/var/run/secrets/deployify/tls";

    /// <summary>The Service annotation that has OpenShift's service CA issue a certificate into a Secret.</summary>
    public const string ServingCertificateAnnotation = "service.beta.openshift.io/serving-cert-secret-name";

    /// <summary>The Secret OpenShift's service CA writes the Service's certificate to.</summary>
    public static string ServingCertificateSecretName(KubernetesServiceManifest svc) => $"{svc.ServiceName}-tls";

    /// <summary>
    /// passthrough and reencrypt send TLS on to the pod, so their Route goes to the service's https
    /// binding, not the plain-HTTP one. Deployed project pods serve no TLS of their own (only
    /// HTTP_PORTS), so with reencrypt Deployify gives them the certificate OpenShift's service CA
    /// issues the Service, and the Kestrel settings to serve HTTPS with it on that port; a container
    /// gets the certificate mounted and is configured to use it by its own settings. passthrough
    /// needs a certificate valid for the Route's host, which only a container can bring.
    /// </summary>
    private static void ApplyRouteTls(KubernetesServiceManifest svc, AspireResource resource, string setting)
    {
        if (svc.RouteTermination is not ("passthrough" or "reencrypt"))
        {
            return;
        }

        var https = svc.Ports
                        .Where(p => p.IsHttp && string.Equals(p.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(p => p.IsExternal)
                        .FirstOrDefault()
                    ?? throw new InvalidOperationException(
                        $"{setting} is '{svc.RouteTermination}', which sends TLS on to the pod, but '{svc.ServiceName}' has " +
                        $"no https endpoint to send it to. Give it one (WithHttpsEndpoint), or set " +
                        $"routes.services.{svc.ServiceName}.termination to 'edge'.");

        if (svc.RouteTermination == "passthrough" && resource.IsProject)
        {
            throw new InvalidOperationException(
                $"{setting} is 'passthrough', which leaves TLS to the pod, but '{svc.ServiceName}' is a project, and " +
                "Deployify gives project pods no certificate for the Route's host. Set " +
                $"routes.services.{svc.ServiceName}.termination to 'reencrypt' for TLS all the way to the pod, or to 'edge'.");
        }

        svc.RouteTargetPort = https.Name;
        if (svc.RouteTermination != "reencrypt")
        {
            return;
        }

        svc.UsesServingCertificate = true;
        if (resource.IsProject)
        {
            svc.Env["HTTPS_PORTS"] = https.ContainerPort.ToString(CultureInfo.InvariantCulture);
            svc.Env["ASPNETCORE_Kestrel__Certificates__Default__Path"] = $"{ServingCertificatePath}/tls.crt";
            svc.Env["ASPNETCORE_Kestrel__Certificates__Default__KeyPath"] = $"{ServingCertificatePath}/tls.key";
        }
    }

    /// <summary>routes.insecureEdgeTerminationPolicy, checked and in the API's spelling.</summary>
    internal static string RouteInsecurePolicy(string? value, string setting = "routes.insecureEdgeTerminationPolicy")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Redirect";
        }

        return s_insecurePolicies.FirstOrDefault(p => p.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"{setting} '{value}' is not valid: use {string.Join(", ", s_insecurePolicies)}.");
    }

    /// <summary>The host part of a registry reference such as <c>registry.example.com:5000/team/app</c>.</summary>
    internal static string? RegistryHost(string? containerRegistry)
    {
        if (string.IsNullOrWhiteSpace(containerRegistry))
        {
            return null;
        }

        var value = containerRegistry.Trim();
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }

        var slash = value.IndexOf('/');
        return slash >= 0 ? value[..slash] : value;
    }

    private static void ApplySecretSettings(
        KubernetesServiceManifest svc, EnvironmentConfig config, KubernetesTargetConfig kubernetesConfig, AspireResource resource)
    {
        svc.SecretBackend = config.Secrets.Backend;
        svc.IsProject = resource.IsProject;
        if (svc.SecretBackend == SecretBackendType.KeyVault)
        {
            var keyVault = config.Secrets.KeyVault;
            svc.KeyVault = keyVault;
            svc.KeyVaultPrefix = KeyVaultPrefix(keyVault, kubernetesConfig);
            if (svc.HasSecret)
            {
                ValidateKeyVault(keyVault);
            }

            return;
        }

        if (svc.SecretBackend != SecretBackendType.Vault)
        {
            return;
        }

        var vault = config.Secrets.Vault;
        svc.VaultMount = vault.Mount;
        svc.VaultPath = VaultServicePath(vault, kubernetesConfig, svc.ServiceName);
        svc.VaultRole = $"{kubernetesConfig.NamespacePrefix}-{svc.ServiceName}";
        svc.VaultSecretsFileName = vault.SecretsFileName;
        svc.VaultAgentAnnotations = new Dictionary<string, string>(vault.AgentAnnotations, StringComparer.Ordinal);
    }

    /// <summary>Key Vault secret name prefix: <c>secretPrefix</c>, or <c>deployify-{namespacePrefix}</c>.</summary>
    public static string KeyVaultPrefix(KeyVaultConfig keyVault, KubernetesTargetConfig kubernetesConfig)
        => KeyVaultSecrets.SecretName(string.IsNullOrWhiteSpace(keyVault.SecretPrefix)
            ? $"deployify-{kubernetesConfig.NamespacePrefix}"
            : keyVault.SecretPrefix);

    private static void ValidateKeyVault(KeyVaultConfig keyVault)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(keyVault.VaultName) && string.IsNullOrWhiteSpace(keyVault.VaultUri))
        {
            missing.Add("vaultName");
        }

        if (string.IsNullOrWhiteSpace(keyVault.TenantId))
        {
            missing.Add("tenantId");
        }

        if (string.IsNullOrWhiteSpace(keyVault.ClientId))
        {
            missing.Add("clientId");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"The KeyVault secret backend on Kubernetes needs secrets.keyVault.{string.Join(", secrets.keyVault.", missing)}.");
        }
    }

    /// <summary>Name of the SecretProviderClass of a service.</summary>
    internal static string SecretProviderClassName(KubernetesServiceManifest svc) => $"{svc.ServiceName}-keyvault";

    /// <summary>Where the CSI driver mounts Key Vault secrets in the container.</summary>
    public const string KeyVaultMountPath = "/mnt/secrets-store";

    /// <summary>Vault KV path of one service's secrets: <c>{pathPrefix}/{namespacePrefix}/{service}</c>.</summary>
    public static string VaultServicePath(VaultConfig vault, KubernetesTargetConfig kubernetesConfig, string service)
        => $"{vault.PathPrefix.Trim('/')}/{kubernetesConfig.NamespacePrefix}/{service}";

    /// <summary>Vault KV path where generated parameter values are kept.</summary>
    public static string VaultParametersPath(VaultConfig vault, KubernetesTargetConfig kubernetesConfig)
        => VaultServicePath(vault, kubernetesConfig, "_parameters");

    /// <summary>Path inside the pod where the Vault agent writes the secrets file.</summary>
    public static string VaultSecretsFilePath(KubernetesServiceManifest svc) => $"/vault/secrets/{svc.VaultSecretsFileName}";

    /// <summary>Placeholders from the last <see cref="Generate"/> call that could not be resolved.</summary>
    public IReadOnlyList<string> Unresolved { get; private set; } = [];

    internal static string NamespaceFor(KubernetesTargetConfig cfg, string service)
        => cfg.SharedNamespace ? cfg.Namespace!.Trim() : $"{cfg.NamespacePrefix}-{service}";

    /// <summary>The first label of a service's Ingress or Route host: the service, then <see cref="KubernetesTargetConfig.IngressHostSuffix"/>.</summary>
    internal static string HostLabel(KubernetesTargetConfig cfg, string service)
        => $"{service}{cfg.IngressHostSuffix?.Trim()}";

    /// <summary>File holding the service's inline secret values; written readable by the owner only.</summary>
    internal const string SecretFileName = "secret.yaml";

    public async Task<List<string>> WriteYamlAsync(
        KubernetesServiceManifest svc,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var dir = Path.Combine(outputDirectory, svc.ServiceName);
        Directory.CreateDirectory(dir);

        var rendered = Render(svc);
        var files = new List<string>();
        foreach (var (name, content) in rendered)
        {
            files.Add(await WriteAsync(dir, name, content, ct));
            if (name == SecretFileName)
            {
                RestrictToOwner(files[^1]);
            }
        }

        // apply reads every manifest in the folder, so one the service no longer has (an Ingress,
        // above all a secret) is deleted rather than applied again. The folder is Deployify's own.
        foreach (var stale in Directory.GetFiles(dir)
                     .Where(f => Path.GetExtension(f) is ".yaml" or ".yml" or ".json" or ".hcl" &&
                                 !rendered.Any(r => r.FileName == Path.GetFileName(f))))
        {
            File.Delete(stale);
        }

        // Whatever the renderers do, an external backend means no secret value on disk.
        if (svc.SecretBackend != SecretBackendType.Inline && svc.HasSecret)
        {
            SecretLeakScanner.EnsureClean(files, svc.SecretData);
        }

        svc.GeneratedFiles = files;
        return files;
    }

    /// <summary>
    /// Every file of one service, in apply order, as (file name, content). The Helm chart writer
    /// and the GitOps tree use the same models, so kubectl, Helm and GitOps deploy identical objects.
    /// </summary>
    internal static IReadOnlyList<(string FileName, string Content)> Render(KubernetesServiceManifest svc)
        => [.. KubernetesManifestBuilder.Build(svc).Select(f => (f.FileName, KubernetesManifestBuilder.ToText(f.Model)))];

    /// <summary>Makes a file that holds secret values readable and writable by its owner only.</summary>
    internal static void RestrictToOwner(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    internal static string SecretName(KubernetesServiceManifest svc) => $"{svc.ServiceName}-secrets";

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes a file with LF line endings, so the output is identical however the repository
    /// is checked out (other writers build their text from raw string literals).
    /// </summary>
    internal static async Task<string> WriteAsync(string dir, string filename, string content, CancellationToken ct)
    {
        var path = Path.Combine(dir, filename);
        await File.WriteAllTextAsync(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);
        return path;
    }

    /// <summary>
    /// Always emits a double-quoted YAML scalar, for the writers that still build YAML as text
    /// (Helm values, GitOps registrations). Unquoted values such as <c>true</c>, <c>8080</c> or an
    /// empty string would be typed as bool/int/null. A JSON string literal is a valid YAML
    /// double-quoted scalar.
    /// </summary>
    internal static string QuoteYaml(string? value)
        => System.Text.Json.JsonSerializer.Serialize(value ?? string.Empty);
}
