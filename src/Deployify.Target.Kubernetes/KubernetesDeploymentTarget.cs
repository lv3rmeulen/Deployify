using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Deployify.Core.SecretBackends.Vault;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

public sealed partial class KubernetesDeploymentTarget(
    IPublisher publisher,
    ILogger<KubernetesDeploymentTarget> logger)
    : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IResourceSourceProvider,
        IServiceLogSource
{
    private readonly KubernetesManifestGenerator _generator = new(logger);
    private readonly KubernetesTrafficShifter _shifter = new(logger);

    /// <summary>A blue-green's Service file, held back at promotion and applied by <see cref="FinishAsync"/>.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _serviceFileAfterSwitch = new();

    /// <summary>
    /// A service's ConfigMap and Secret as they were before the rollout, kept in memory only so
    /// no secret reaches the journal. A rollback in a later process can't restore them.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CapturedConfig> _configBefore = new();

    private sealed record CapturedConfig(
        Dictionary<string, string>? ConfigMap,
        bool SecretCaptured,
        IReadOnlyDictionary<string, SensitiveValue>? Secret);

    /// <summary>Creates Vault clients; replaceable in tests.</summary>
    internal Func<VaultConfig, VaultClient> VaultClientFactory { get; init; } = c => VaultClient.FromConfig(c);

    /// <summary>Creates Key Vault clients; replaceable in tests.</summary>
    internal Func<KeyVaultConfig, IKeyVaultClient> KeyVaultClientFactory { get; init; } = c => new AzureCliKeyVaultClient(c.SubscriptionId);

    /// <summary>Starts kubectl; replaceable in tests.</summary>
    internal IProcessRunner Processes { get; init; } = ProcessRunner.Default;

    /// <summary>The wait between reads of a Route's status (see <see cref="KubernetesRouteAdmission"/>); tests replace it.</summary>
    internal Func<TimeSpan, CancellationToken, Task> RoutePollDelay { get; set; } = Task.Delay;

    private Task<bool> KubectlAvailableAsync(CancellationToken ct) => KubectlRunner.IsAvailableAsync(Processes, ct);

    private KubectlRunner Kubectl(KubernetesTargetConfig cfg, ILogger? log = null) => new(cfg, log ?? logger, Processes);

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends { get; } =
        [SecretBackendType.KubernetesSecret, SecretBackendType.Vault, SecretBackendType.KeyVault];

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
    {
        var kubernetesConfig = GetConfig(config);
        return config.Secrets.Backend switch
        {
            SecretBackendType.KubernetesSecret => new KubernetesSecretStore(
                Kubectl(kubernetesConfig, storeLogger), SecretsNamespace(kubernetesConfig),
                createNamespace: !kubernetesConfig.SharedNamespace),
            SecretBackendType.Vault => new VaultSecretStore(
                () => VaultClientFactory(config.Secrets.Vault), config.Secrets.Vault.Mount,
                KubernetesManifestGenerator.VaultParametersPath(config.Secrets.Vault, kubernetesConfig)),
            SecretBackendType.KeyVault => new KeyVaultSecretStore(
                KeyVaultClientFactory(config.Secrets.KeyVault), KeyVaultSecrets.VaultName(config.Secrets.KeyVault),
                KubernetesManifestGenerator.KeyVaultPrefix(config.Secrets.KeyVault, kubernetesConfig)),
            _ => throw new NotSupportedException($"Kubernetes has no {config.Secrets.Backend} secret store.")
        };
    }

    /// <summary>Namespace holding the generated-parameters Secret: {prefix}-system, or the shared namespace.</summary>
    public static string SecretsNamespace(KubernetesTargetConfig cfg)
        => cfg.SharedNamespace ? cfg.Namespace!.Trim() : $"{cfg.NamespacePrefix}-system";

    /// <summary>
    /// Puts a service's secrets in their backend before its manifests are applied. Returns true
    /// when values changed in a way running pods won't pick up by themselves.
    /// </summary>
    internal async Task<bool> SyncSecretsAsync(
        KubernetesServiceManifest svc, EnvironmentConfig config, IKubernetesSecretClient cluster, CancellationToken ct)
    {
        // Writing to the namespace labels it as this service's. The GitOps targets get here without
        // anything to write, and then must not need the cluster.
        if (svc.RegistrySecret is not null || svc.UsesSecretRefs)
        {
            await EnsureNamespaceIsFreeAsync(svc, cluster, ct);
        }

        // A new pull secret needs no restart: the kubelet reads it when it next pulls an image.
        if (svc.RegistrySecret is { } registry)
        {
            await SyncRegistrySecretAsync(svc, registry, cluster, ct);
        }

        if (!svc.HasSecret || svc.SecretBackend == SecretBackendType.Inline)
        {
            return false;
        }

        var changed = false;
        if (svc.UsesKeyVaultCsi)
        {
            // The CSI driver creates and updates the {service}-secrets Secret itself; Deployify
            // only puts the values in the vault.
            var keyVault = svc.KeyVault!;
            var client = KeyVaultClientFactory(keyVault);
            var vaultName = KeyVaultSecrets.VaultName(keyVault);
            var tags = new Dictionary<string, string>
            {
                [KeyVaultSecrets.StoreTag] = svc.KeyVaultPrefix!,
                [KeyVaultSecrets.AppTag] = svc.ServiceName
            };
            var data = svc.SecretData;
            foreach (var (id, name) in svc.KeyVaultObjectNames.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                var (version, written, existed) = await KeyVaultSecrets.SetIfChangedAsync(client, vaultName, name, data[id], tags, ct);
                changed |= written && existed;
                config.Secrets.References[$"{svc.ServiceName}/{id}"] = new SecretReference
                {
                    Backend = SecretBackendType.KeyVault,
                    Location = KeyVaultSecrets.SecretUrl(keyVault, name),
                    Key = id,
                    Version = version
                };
            }

            return changed;
        }

        if (svc.UsesSecretRefs)
        {
            var name = KubernetesManifestGenerator.SecretName(svc);
            var before = await cluster.GetResourceVersionAsync("secret", svc.Namespace, name, ct);
            await EnsureServiceNamespaceAsync(svc, cluster, ct);
            var after = await KubernetesOwnedSecret.ApplyAsync(
                cluster, svc.Namespace, name, svc.SecretData, KubernetesOwnedSecret.Labels(svc), ct);
            changed = before is not null && before != after;
            foreach (var key in svc.SecretData.Keys)
            {
                config.Secrets.References[$"{svc.ServiceName}/{key}"] = new SecretReference
                {
                    Backend = SecretBackendType.KubernetesSecret,
                    Location = $"{svc.Namespace}/{name}",
                    Key = key,
                    Version = after
                };
            }
        }

        if (svc.UsesVaultAgent)
        {
            var vault = config.Secrets.Vault;
            using var client = VaultClientFactory(vault);
            var (version, written) = await client.WriteKvIfChangedAsync(svc.VaultMount, svc.VaultPath!, svc.SecretData, ct);
            // The agent re-renders static secrets on its own schedule; restart so the change is immediate.
            changed |= written && version > 1;
            if (vault.ManageAuth)
            {
                await WriteVaultAuthAsync(client, vault, svc, ct);
            }

            foreach (var key in svc.SecretData.Keys)
            {
                config.Secrets.References[$"{svc.ServiceName}/{key}"] = new SecretReference
                {
                    Backend = SecretBackendType.Vault,
                    Location = svc.VaultKvApiPath!,
                    Key = key,
                    Version = version.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
            }
        }

        return changed;
    }

    /// <summary>
    /// Throws when the service's namespace exists and is Deployify's for another service, which
    /// happens when two environments' prefixes and service names run together; see
    /// <see cref="KubernetesNamespaces.Conflict"/>. Deploying would relabel it as this environment's,
    /// and the other environment would then plan to create its service again.
    /// </summary>
    internal static async Task EnsureNamespaceIsFreeAsync(
        KubernetesServiceManifest svc, IKubernetesSecretClient cluster, CancellationToken ct)
    {
        if (svc.SharedNamespace)
        {
            // One namespace for every service (kubernetes.namespace): it is claimed for the environment,
            // or the write stops here if another environment has it.
            await KubernetesSharedNamespace.ClaimAsync(cluster, svc.Namespace, svc.EnvironmentName, ct);
            await KubernetesSharedNamespace.EnsureNotTakenAsync(cluster, svc.Namespace, svc.EnvironmentName, svc.ServiceName, ct);
            return;
        }

        var labels = await cluster.GetNamespaceLabelsAsync(svc.Namespace, ct);
        if (KubernetesNamespaces.Conflict(svc.ServiceName, svc.Namespace, labels) is { } conflict)
        {
            throw new InvalidOperationException(conflict);
        }

        if (KubernetesNamespaces.IsDataOnly(labels))
        {
            // The service comes back to the data it left: it is a deployed service again. Applied by
            // the field manager that set the label, which drops it.
            await cluster.ServerSideApplyAsync(
                KubernetesSecretManifest.Namespace(svc.Namespace, KubernetesNamespaces.Labels(svc.ServiceName)), ct);
        }
    }

    /// <summary>
    /// Creates the service's own namespace, labelled as its, if this is its first deploy. A shared
    /// namespace (kubernetes.namespace) already exists, and isn't Deployify's to create or label.
    /// </summary>
    internal static async Task EnsureServiceNamespaceAsync(
        KubernetesServiceManifest svc, IKubernetesSecretClient cluster, CancellationToken ct)
    {
        if (!svc.SharedNamespace)
        {
            await cluster.ServerSideApplyAsync(KubernetesSecretManifest.Namespace(svc.Namespace, KubernetesNamespaces.Labels(svc.ServiceName)), ct);
        }
    }

    /// <summary>
    /// Puts the registry login in the service's namespace as a docker-registry Secret, creating
    /// the namespace first if this is the service's first deploy.
    /// </summary>
    internal static async Task SyncRegistrySecretAsync(
        KubernetesServiceManifest svc, RegistryPullSecret registry, IKubernetesSecretClient cluster, CancellationToken ct)
    {
        var username = Secrets.Resolve(registry.Username)
                       ?? throw new InvalidOperationException(
                           "kubernetes.registryCredentials.username is not set" + EnvHint(registry.Username) + ".");
        var password = Secrets.Resolve(registry.Password)
                       ?? throw new InvalidOperationException(
                           "kubernetes.registryCredentials.password is not set" + EnvHint(registry.Password) +
                           ". Use an \"env:NAME\" reference.");

        await EnsureServiceNamespaceAsync(svc, cluster, ct);
        await cluster.ServerSideApplyAsync(KubernetesSecretManifest.DockerRegistry(
            svc.Namespace, registry.Name, registry.Server, username, new SensitiveValue(password),
            new Dictionary<string, string> { ["deployify/role"] = "registry" }), ct);

        static string EnvHint(string? configured)
            => configured is not null && configured.StartsWith(Secrets.EnvPrefix, StringComparison.Ordinal)
                ? $" (environment variable {configured[Secrets.EnvPrefix.Length..]} is empty)"
                : string.Empty;
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.Kubernetes;
    public string DisplayName => "Kubernetes";

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        if (await KubectlAvailableAsync(ct))
        {
            return await Kubectl(kubernetesConfig).PingAsync(ct);
        }

        using var api = await KubernetesApiClient.CreateAsync(kubernetesConfig, logger, ct);
        return await api.PingAsync(ct)
            ? (true, null)
            : (false, "Cannot reach Kubernetes API. Check your kubeconfig.");
    }

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct);
        var paths = new List<string>();
        foreach (var svc in services)
        {
            paths.AddRange(await _generator.WriteYamlAsync(svc, outputDirectory, ct));
        }

        return paths;
    }

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct);
        var results = new List<ValidationResult>();

        if (await KubectlAvailableAsync(ct))
        {
            var kubectl = Kubectl(kubernetesConfig);
            // A shared namespace exists already; listing every namespace would need rights outside it.
            var existing = kubernetesConfig.SharedNamespace
                ? []
                : await kubectl.GetOwnedNamespacesAsync(kubernetesConfig.NamespacePrefix, ct);
            foreach (var svc in services)
            {
                var namespaceExists = svc.SharedNamespace || existing.Contains(svc.Namespace, StringComparer.OrdinalIgnoreCase);
                foreach (var file in await _generator.WriteYamlAsync(svc, outputDirectory, ct))
                {
                    // The Namespace itself is cluster-scoped: the server can always dry-run it.
                    var serverSide = namespaceExists || Path.GetFileName(file) == "namespace.yaml";
                    results.Add(new ValidationResult
                    {
                        ArtifactName = file,
                        Errors = await kubectl.ValidateFileAsync(file, ct, namespaceExists: serverSide)
                    });
                }
            }
        }
        else
        {
            logger.LogWarning("kubectl not found - skipping server-side validation.");
            foreach (var svc in services)
            {
                foreach (var file in await _generator.WriteYamlAsync(svc, outputDirectory, ct))
                {
                    results.Add(new ValidationResult { ArtifactName = file, Errors = [] });
                }
            }
        }

        return results;
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct);

        // Generate YAML artifacts to disk — apply will use these
        foreach (var svc in services)
        {
            await _generator.WriteYamlAsync(svc, outputDirectory, ct);
        }

        return PlanResult.FromDiff(await CompareWithClusterAsync(services, JobNamespaces(manifest, kubernetesConfig), kubernetesConfig, config, outputDirectory, ct));
    }

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct);
        var results = new List<DeploymentResult>();
        var useKubectl = await KubectlAvailableAsync(ct);
        var kubectl = useKubectl ? Kubectl(kubernetesConfig) : null;

        foreach (var svc in services)
        {
            var svcDir = Path.Combine(outputDirectory, svc.ServiceName);
            if (!Directory.Exists(svcDir))
            {
                results.Add(new DeploymentResult
                {
                    ServiceName = svc.ServiceName, Success = false,
                    Error = $"Artifact directory not found: {svcDir}. Run 'deployify plan' first."
                });
                continue;
            }

            // Read files already written by plan — do not regenerate
            var files = Directory.GetFiles(svcDir, "*.yaml").ToList();
            try
            {
                if (kubectl is not null)
                {
                    await EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
                    // Secrets go to their backend first, so the pods find them when they start.
                    var secretsChanged = await SyncSecretsAsync(svc, config, kubectl, ct);
                    var inlineBefore = await InlineSecretVersionAsync(svc, kubectl, ct);
                    var pods = await KubernetesAutoscaler.BeforeApplyAsync(kubectl, svc, ct);
                    var (ok, output) = await kubectl.ApplyDirectoryAsync(svcDir, ct, KubernetesOwnedSecret.InlineStep(svc, kubectl));
                    if (ok)
                    {
                        secretsChanged |= await InlineSecretChangedAsync(svc, kubectl, inlineBefore, ct);
                        logger.LogInformation("[kubectl] {Name}: {Out}", svc.ServiceName, output.Trim());
                        if (secretsChanged && await kubectl.RolloutRestartAsync(svc.ServiceName, svc.Namespace, ct) is { } reason)
                        {
                            logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted: {Reason}", svc.ServiceName, reason);
                        }

                        await KubernetesAutoscaler.KeepPodsAsync(kubectl, svc, pods, ct);
                        await PruneStaleAsync(kubectl, svc, files, kubernetesConfig, ct);

                        if (await CheckAdmissionAsync(kubectl, svc, ct) is { } refused)
                        {
                            results.Add(new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = refused });
                            continue;
                        }

                        results.Add(new DeploymentResult { ServiceName = svc.ServiceName, DeploymentId = $"ns/{svc.Namespace}", Success = true });
                        continue;
                    }

                    // kubectl reached the cluster and was told no (an invalid object, a webhook, RBAC): that
                    // is the answer. Trying again through the API would apply part of it a second way and
                    // hide kubectl's error behind the API's.
                    results.Add(new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = output.Trim() });
                    continue;
                }

                // Only without kubectl, inside a cluster: see KubernetesApiClient.
                results.Add(await ApplyViaApiAsync(svc, files, kubernetesConfig, config, ct));
            }
            catch (Exception ex)
            {
                results.Add(new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = ex.Message });
            }
        }

        return results;
    }

    public async Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => await publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        return
        [
            .. (await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct)).Select(Explain)
        ];
    }

    private static ServiceExplanation Explain(KubernetesServiceManifest svc)
    {
        var explanation = new ServiceExplanation
        {
            Name = svc.ServiceName,
            Image = svc.Image,
            ImageTag = svc.ImageTag,
            Count = svc.Replicas,
            Env = ResolvedEnvironment.ForDisplay(svc.Env, svc.SecretEnv),
            Ports = [.. svc.Ports.Select(p => $"{p.Name}:{p.ContainerPort}/{p.Protocol}")],
            Dependencies = svc.Dependencies,
            AdditionalInfo = new Dictionary<string, string>
            {
                ["namespace"] = svc.Namespace,
                ["ingress"] = svc.HasIngress
                    ? string.Join(", ", svc.Hosts.Select(h => $"{(svc.IngressTlsSecretName is null ? "http" : "https")}://{h}"))
                    : "no",
                ["cpu"] = $"req:{OrNone(svc.CpuRequest)} limit:{OrNone(svc.CpuLimit)}",
                ["memory"] = $"req:{OrNone(svc.MemoryRequest)} limit:{OrNone(svc.MemoryLimit)}",
                ["autoscaling"] = svc.Autoscaler?.ToString() ?? "no",
                ["configmap"] = svc.HasConfigMap ? "yes" : "no",
                ["secret"] = !svc.HasSecret ? "no"
                    : svc.UsesVaultAgent ? $"vault: {svc.VaultKvApiPath}"
                    : svc.UsesKeyVaultCsi ? $"key vault {KeyVaultSecrets.VaultName(svc.KeyVault!)} via {KubernetesManifestGenerator.SecretProviderClassName(svc)}"
                    : svc.UsesSecretRefs ? $"{KubernetesManifestGenerator.SecretName(svc)} (applied by apply, not written to disk)"
                    : KubernetesManifestGenerator.SecretName(svc),
                ["volumes"] = svc.Volumes.Count == 0 ? "no"
                    : string.Join(", ", svc.Volumes.Select(v =>
                        $"{v.Name} → {v.MountPath}{(v.ReadOnly ? " (read-only)" : "")}, claim {v.ClaimName} ({v.Size}{(v.StorageClassName is null ? "" : ", " + v.StorageClassName)})"))
            }
        };

        if (svc.Probes.Count > 0 && svc.HealthCheckType != HealthCheckTypes.None)
        {
            explanation.AdditionalInfo["probes"] = string.Join(", ", svc.Probes);
        }

        if (svc.Gateway is { } gateway)
        {
            explanation.AdditionalInfo["gateway"] =
                $"{string.Join(", ", svc.Hosts.Select(h => $"{(gateway.Https ? "https" : "http")}://{h}"))} through {gateway.In(svc.Namespace)}";
        }

        // Only with Routes or restricted pods turned on (the OpenShift target), so plain
        // Kubernetes explanations stay as they were.
        if (svc.HasRoute)
        {
            explanation.AdditionalInfo["route"] = svc.Hosts.FirstOrDefault()?.ToString() ?? "host assigned by OpenShift";
            explanation.AdditionalInfo["route tls"] = svc.RouteTermination;
        }

        if (svc.RestrictedPodSecurity)
        {
            explanation.AdditionalInfo["pod security"] = svc.UnprivilegedPortStart is { } port
                ? $"restricted, ports from {port} unprivileged (net.ipv4.ip_unprivileged_port_start)"
                : "restricted";
        }

        return explanation;
    }

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        return 
        [
            .. (await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct))
                .SelectMany(svc => svc.Dependencies.Select(dep => new ServiceDependency { From = dep, To = svc.ServiceName }))
        ];
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var kubernetesConfig = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, kubernetesConfig, ct);
        foreach (var svc in services)
        {
            await _generator.WriteYamlAsync(svc, outputDirectory, ct);
        }

        return await CompareWithClusterAsync(services, JobNamespaces(manifest, kubernetesConfig), kubernetesConfig, config, outputDirectory, ct);
    }

    /// <summary>
    /// The namespaces the manifest's run-once jobs run in. They carry the labels of a service's, so plan
    /// must not take them for services the AppHost no longer has.
    /// </summary>
    /// <summary>
    /// How the run-once jobs show up among what's deployed: their namespaces, or, in a shared
    /// namespace (kubernetes.namespace), their names.
    /// </summary>
    internal static IReadOnlyCollection<string> JobNamespaces(AspireManifest manifest, KubernetesTargetConfig cfg)
        => [.. manifest.JobNames().Select(job => cfg.SharedNamespace ? job : KubernetesManifestGenerator.NamespaceFor(cfg, job))];

    /// <summary>How a service shows up among what's deployed: its namespace, or in a shared namespace its name.</summary>
    private static string DeployedKey(KubernetesServiceManifest svc) => svc.SharedNamespace ? svc.ServiceName : svc.Namespace;

    /// <summary>Every service as Unknown, because the cluster couldn't be asked about any of them.</summary>
    internal static List<DiffEntry> Unreachable(IEnumerable<KubernetesServiceManifest> services, Exception ex)
        => [.. services.Select(s => new DiffEntry
        {
            ServiceName = s.ServiceName, Kind = DiffKind.Unknown, Reason = $"could not reach the cluster: {ex.Message}"
        })];

    /// <summary>
    /// Compares every service's generated YAML with the cluster; plan and diff both use this,
    /// so they always agree. A service whose namespace is missing is Added, one kubectl diff
    /// finds identical is Unchanged, one it finds different is Changed. When the comparison
    /// itself fails (kubectl diff errors, or only the API fallback is available) the service
    /// is Unknown, with the reason, rather than guessed. So is every service when the cluster
    /// can't be reached: reporting them as Added would look like a first deploy, in --output json
    /// and in PR comments, and would hide that nothing was compared.
    /// </summary>
    private async Task<List<DiffEntry>> CompareWithClusterAsync(
        IReadOnlyList<KubernetesServiceManifest> services, IReadOnlyCollection<string> jobNamespaces, KubernetesTargetConfig kubernetesConfig,
        EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        var kubectl = await KubectlAvailableAsync(ct) ? Kubectl(kubernetesConfig) : null;

        IReadOnlyList<string> existingNs;
        try
        {
            if (kubernetesConfig.SharedNamespace)
            {
                if (kubectl is null)
                {
                    return
                    [
                        .. services.Select(s => new DiffEntry
                        {
                            ServiceName = s.ServiceName, Kind = DiffKind.Unknown,
                            Reason = "kubectl is not installed, and the API fallback can't tell what's deployed in a shared namespace"
                        })
                    ];
                }

                // The environment's services in its namespace (none if it isn't the environment's yet).
                existingNs = (await KubernetesSharedNamespace.FindAsync(kubectl, kubernetesConfig, ct)).Services;
            }
            else if (kubectl is not null)
            {
                existingNs = await kubectl.GetOwnedNamespacesAsync(kubernetesConfig.NamespacePrefix, ct);
            }
            else
            {
                using var api = await KubernetesApiClient.CreateAsync(kubernetesConfig, logger, ct);
                existingNs = await api.GetOwnedNamespacesAsync(kubernetesConfig.NamespacePrefix, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unreachable(services, ex);
        }

        var existing = existingNs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = new List<DiffEntry>();
        foreach (var svc in services)
        {
            if (!existing.Contains(DeployedKey(svc)))
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Added });
                continue;
            }

            if (kubectl is null)
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = svc.ServiceName, Kind = DiffKind.Unknown,
                    Reason = "kubectl is not installed, and the API fallback can't diff manifests"
                });
                continue;
            }

            var svcDir = Path.Combine(outputDirectory, svc.ServiceName);
            // An inline Secret is compared by its keys: kubectl diff would show its values.
            var diff = svc.WritesSecretManifest
                ? await kubectl.DiffFilesAsync(KubectlRunner.ManifestFiles(svcDir)
                    .Where(f => Path.GetFileName(f) != KubernetesManifestGenerator.SecretFileName).ToList(), ct)
                : await kubectl.DiffFileAsync(svcDir, ct);
            if (diff.Kind == KubectlDiffKind.Failed)
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unknown, Reason = diff.Text });
                continue;
            }

            string? secretChange, stopped;
            try
            {
                // Secrets that aren't in the files at all: apply writes them, and restarts the pods.
                secretChange = await DescribeSecretChangeAsync(svc, config, kubectl, ct);
                stopped = await KubernetesAutoscaler.DescribeStoppedAsync(kubectl, svc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = svc.ServiceName, Kind = DiffKind.Unknown,
                    Reason = $"could not read its secrets: {ex.Message}"
                });
                continue;
            }

            // kubectl diff only compares what the files hold; apply also deletes what they no longer do.
            IReadOnlyList<StaleObject> stale;
            try
            {
                stale = await KubernetesPruner.FindAsync(kubectl, svc, Directory.GetFiles(svcDir, "*.yaml"), kubernetesConfig, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = svc.ServiceName, Kind = DiffKind.Unknown,
                    Reason = $"could not list what apply would remove: {ex.Message}"
                });
                continue;
            }

            if (diff.Kind == KubectlDiffKind.Same && stale.Count == 0 && secretChange is null && stopped is null)
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unchanged });
                continue;
            }

            var removals = string.Join("\n", stale.Select(s => $"- {s} (no longer generated; apply deletes it)"));
            entries.Add(new DiffEntry
            {
                ServiceName = svc.ServiceName, Kind = DiffKind.Changed, Field = "manifest",
                NewValue = string.Join("\n", new[] { diff.Text, secretChange ?? "", stopped ?? "", removals }.Where(t => t.Length > 0))
            });
        }

        // A run-once job runs in a namespace of its own too: it is wanted, not a service that left.
        var desiredNs = services.Select(DeployedKey).Concat(jobNamespaces).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefix = kubernetesConfig.SharedNamespace ? "" : kubernetesConfig.NamespacePrefix + "-";
        foreach (var ns in existingNs.Where(ns => !desiredNs.Contains(ns)))
        {
            entries.Add(new DiffEntry
            {
                ServiceName = ns.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? ns[prefix.Length..] : ns,
                Kind = DiffKind.Removed
            });
        }

        return entries;
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>How long destroy waits for one namespace (and everything in it) to be deleted.</summary>
    private static readonly TimeSpan s_namespaceDeleteTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Every service gets a namespace of its own, labelled managed-by=deployify; those
    /// namespaces under the configured prefix are what Deployify owns here.
    /// </summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlForLifecycleAsync(cfg, ct);
        if (cfg.SharedNamespace)
        {
            var shared = cfg.Namespace!.Trim();
            return
            [
                .. (await KubernetesSharedNamespace.FindAsync(kubectl, cfg, ct)).Services
                    .Select(s => new ManagedService(s, TargetId: $"{shared}/{s}"))
            ];
        }

        var prefix = cfg.NamespacePrefix + "-";
        return
        [
            .. (await kubectl.GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct))
                .Select(ns => new ManagedService(ns[prefix.Length..], TargetId: ns))
        ];
    }

    /// <summary>
    /// Deletes the service's namespace, which takes its Deployment, Service, ConfigMap and Secret
    /// with it. Only a namespace that is this environment's service namespace (see
    /// <see cref="KubernetesNamespaces.Owns"/>) is ever deleted, and never one that also holds
    /// Deployify's state or generated parameter values.
    /// </summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlForLifecycleAsync(cfg, ct);
        if (cfg.SharedNamespace)
        {
            await DeleteFromSharedNamespaceAsync(kubectl, cfg, service, options, ct);
            return;
        }

        var ns = KubernetesManifestGenerator.NamespaceFor(cfg, service);
        var managed = await kubectl.GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct, includeDataOnly: true);
        if (!managed.Contains(ns, StringComparer.Ordinal))
        {
            logger.LogInformation("Namespace {Namespace} is not there (or not this environment's); nothing to delete.", ns);
            return;
        }

        await EnsureHoldsNoDeployifyDataAsync(kubectl, ns, service, ct);
        var claims = await kubectl.ListNamesAsync("persistentvolumeclaims", ns, KubectlRunner.ManagedBySelector, ct);
        if (claims.Count > 0 && !options.RemoveVolumes)
        {
            // Volumes hold data: without --volumes the service goes and its claims stay, as Compose
            // keeps its volumes. Its pods, ReplicaSets and job pods go with their owners.
            var kinds = "deployments,services,jobs,configmaps,secrets,serviceaccounts,ingresses" +
                        (cfg.Routes is { Enabled: true } ? ",routes" : "");
            await kubectl.DeleteBySelectorAsync(kinds, ns, KubectlRunner.ManagedBySelector, s_namespaceDeleteTimeout, ct);
            await KubernetesPruner.DeleteHttpRoutesAsync(kubectl, cfg, ns, KubectlRunner.ManagedBySelector, s_namespaceDeleteTimeout, ct);
            await KubernetesPruner.DeleteAutoscalersAsync(kubectl, ns, KubectlRunner.ManagedBySelector, s_namespaceDeleteTimeout, ct);
            var labels = KubernetesNamespaces.Labels(service);
            labels[KubernetesNamespaces.DataOnlyLabel] = "true";
            await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Namespace(ns, labels), ct);
            logger.LogInformation(
                "Removed {Service} from {Namespace}, keeping its volumes ({Claims}) with their data. Destroy with --volumes deletes them.",
                service, ns, string.Join(", ", claims));
            return;
        }

        await kubectl.DeleteNamespaceOrThrowAsync(ns, s_namespaceDeleteTimeout, ct);
        logger.LogInformation("Deleted namespace {Namespace}.", ns);
    }

    /// <summary>
    /// With --volumes, after every service went: the namespaces that only held the kept volumes of
    /// services removed before (see <see cref="KubernetesNamespaces.DataOnlyLabel"/>).
    /// </summary>
    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        if (GetConfig(config) is { SharedNamespace: true } sharedCfg)
        {
            return await DestroyInSharedNamespaceAsync(sharedCfg, options, ct);
        }

        if (!options.RemoveVolumes)
        {
            return [];
        }

        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlForLifecycleAsync(cfg, ct);
        var services = await kubectl.GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct);
        var removed = new List<string>();
        foreach (var ns in (await kubectl.GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct, includeDataOnly: true)).Except(services))
        {
            await EnsureHoldsNoDeployifyDataAsync(kubectl, ns, ns[(cfg.NamespacePrefix.Length + 1)..], ct);
            await kubectl.DeleteNamespaceOrThrowAsync(ns, s_namespaceDeleteTimeout, ct);
            removed.Add($"namespace {ns} with the volumes of a removed service");
        }

        return removed;
    }

    /// <summary>
    /// Removes one service from a shared namespace (kubernetes.namespace): its own objects, found by the
    /// environment's label (<see cref="KubernetesSharedNamespace.EnvironmentLabel"/>, which a Helm release's
    /// objects keep too) and <c>app: {service}</c>; the Secrets Deployify writes beside them (Deployify's
    /// label and <c>app: {service}</c>); and its rollback copies. Other services' objects, and anything not
    /// Deployify's, stay. As with a namespace of its own, the service's volumes stay unless
    /// <see cref="DeleteOptions.RemoveVolumes"/>, and with them the service counts as removed with its data kept.
    /// </summary>
    private async Task DeleteFromSharedNamespaceAsync(
        KubectlRunner kubectl, KubernetesTargetConfig cfg, string service, DeleteOptions options, CancellationToken ct)
    {
        var ns = cfg.Namespace!.Trim();
        // Not whether the service is still found: after a Helm uninstall only what Deployify wrote beside
        // the release is left, which carries no environment label.
        if (await KubernetesSharedNamespace.OwnerAsync(kubectl, ns, ct) != KubernetesSharedNamespace.EnvironmentOf(cfg))
        {
            logger.LogInformation("Namespace {Namespace} isn't this environment's; nothing of '{Service}' to delete.", ns, service);
            return;
        }

        var own = $"{KubernetesSharedNamespace.Selector(cfg)},app={service}";
        var kinds = "deployments,services,jobs,configmaps,secrets,serviceaccounts,ingresses" +
                    (cfg.Routes is { Enabled: true } ? ",routes" : "") +
                    (await kubectl.ServesApiCachedAsync(KubernetesPruner.SecretProviderClassApi, ct) ? ",secretproviderclasses" : "");
        await kubectl.DeleteBySelectorAsync(kinds, ns, own, s_namespaceDeleteTimeout, ct);
        await KubernetesPruner.DeleteHttpRoutesAsync(kubectl, cfg, ns, own, s_namespaceDeleteTimeout, ct);
        await KubernetesPruner.DeleteAutoscalersAsync(kubectl, ns, own, s_namespaceDeleteTimeout, ct);
        await kubectl.DeleteBySelectorAsync("configmaps,secrets", ns, $"{KubectlRunner.ManagedBySelector},app={service}",
            s_namespaceDeleteTimeout, ct);
        await kubectl.DeleteBySelectorAsync("configmaps,secrets", ns, $"{KubectlRunner.ManagedBySelector},{RollbackOfLabel}={service}",
            s_namespaceDeleteTimeout, ct);

        var claims = await kubectl.ListNamesAsync("persistentvolumeclaims", ns, own, ct);
        if (claims.Count > 0 && !options.RemoveVolumes)
        {
            logger.LogInformation(
                "Removed {Service} from {Namespace}, keeping its volumes ({Claims}) with their data. Destroy with --volumes deletes them.",
                service, ns, string.Join(", ", claims));
            return;
        }

        if (claims.Count > 0)
        {
            await kubectl.DeleteBySelectorAsync("persistentvolumeclaims", ns, own, s_namespaceDeleteTimeout, ct);
        }

        logger.LogInformation("Deleted {Service}'s objects from namespace {Namespace}.", service, ns);
    }

    /// <summary>
    /// After every service of the environment went from its shared namespace: with --volumes, the
    /// volumes of services removed before; then, with nothing of the environment left, the registry
    /// Secret and the namespace's claim (<see cref="KubernetesSharedNamespace.MarkerName"/>), so another
    /// environment may use it. The namespace itself stays: it isn't Deployify's.
    /// </summary>
    private async Task<IReadOnlyList<string>> DestroyInSharedNamespaceAsync(
        KubernetesTargetConfig cfg, DeleteOptions options, CancellationToken ct)
    {
        var kubectl = await RequireKubectlForLifecycleAsync(cfg, ct);
        var ns = cfg.Namespace!.Trim();
        var removed = new List<string>();
        if (options.RemoveVolumes)
        {
            foreach (var service in (await KubernetesSharedNamespace.FindAsync(kubectl, cfg, ct)).DataOnly)
            {
                await kubectl.DeleteBySelectorAsync("persistentvolumeclaims", ns, $"{KubernetesSharedNamespace.Selector(cfg)},app={service}",
                    s_namespaceDeleteTimeout, ct);
                removed.Add($"the volumes of '{service}', a removed service, in namespace {ns}");
            }
        }

        if ((await KubernetesSharedNamespace.FindAsync(kubectl, cfg, ct)) is { Services.Count: 0, DataOnly.Count: 0 } &&
            await KubernetesSharedNamespace.OwnerAsync(kubectl, ns, ct) == KubernetesSharedNamespace.EnvironmentOf(cfg))
        {
            await kubectl.DeleteBySelectorAsync("secrets", ns, $"{KubectlRunner.ManagedBySelector},deployify/role=registry",
                s_namespaceDeleteTimeout, ct);
            if (await KubernetesSharedNamespace.ReleaseAsync(kubectl, cfg, ct))
            {
                removed.Add($"the claim on namespace {ns} (ConfigMap {KubernetesSharedNamespace.MarkerName}), so another environment may use it");
            }
        }

        return removed;
    }

    /// <summary>
    /// Throws when <paramref name="ns"/> holds Deployify's state (the Kubernetes state backend) or the
    /// generated parameter values (the KubernetesSecret secret backend). A service whose namespace
    /// has the same name as one of those, such as <c>system</c> next to <c>{prefix}-system</c>, would
    /// otherwise take them with it.
    /// </summary>
    internal static async Task EnsureHoldsNoDeployifyDataAsync(KubectlRunner kubectl, string ns, string service, CancellationToken ct)
    {
        string? what = null;
        if ((await kubectl.ListNamesAsync("secret", ns, $"{Deployify.Core.State.KubernetesStateBackend.StateLabel}=true", ct)).Count > 0)
        {
            what = "Deployify's state (the Kubernetes state backend)";
        }
        else if ((await kubectl.ListNamesAsync("secret", ns, KubectlRunner.ManagedBySelector, ct)).Contains(KubernetesSecretStore.DefaultName))
        {
            what = $"the generated parameter values (Secret {KubernetesSecretStore.DefaultName})";
        }

        if (what is not null)
        {
            throw new InvalidOperationException(
                $"Not deleting namespace {ns} of '{service}': it also holds {what}, which deleting it would destroy. " +
                "Move that elsewhere first, or delete the service's objects by hand.");
        }
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kept = new List<string>
        {
            cfg.SharedNamespace
                ? $"namespace {SecretsNamespace(cfg)} itself, the generated parameter values in it (Secret {KubernetesSecretStore.DefaultName}), " +
                  "and Vault / Key Vault secrets"
                : $"the secrets namespace '{SecretsNamespace(cfg)}' with generated parameter values, and Vault / Key Vault secrets"
        };
        if (options.KeepSecrets)
        {
            kept.Add(cfg.SharedNamespace
                ? "not the services' own Kubernetes Secrets: they're deleted with their services, so --keep-secrets can't keep them"
                : "not the services' own Kubernetes Secrets: they live in the service namespaces, so --keep-secrets can't keep them");
        }

        if (!options.RemoveVolumes)
        {
            kept.Add("the volumes (PersistentVolumeClaims) of services that have them, with their data, each in its service's " +
                     "namespace; --volumes deletes them");
        }

        return Task.FromResult<IReadOnlyList<string>>(kept);
    }

    private async Task<KubectlRunner> RequireKubectlForLifecycleAsync(KubernetesTargetConfig cfg, CancellationToken ct)
        => await KubectlAvailableAsync(ct)
            ? Kubectl(cfg)
            : throw new InvalidOperationException("Destroy and prune on Kubernetes need kubectl on PATH.");

    // ── Resource server ───────────────────────────────────────────────────────

    /// <summary>The environment's Deployments and pods, for <c>deployify dashboard</c>.</summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    {
        var sourceLogger = loggers.CreateLogger<KubernetesResourceSource>();
        var cfg = GetConfig(config);
        return new KubernetesResourceSource(cfg, Kubectl(cfg, sourceLogger), options, sourceLogger);
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary><c>kubectl logs</c> of the service's pods, in its own namespace.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        if (!await KubectlAvailableAsync(ct))
        {
            throw new ServiceLogsException("Reading logs on Kubernetes needs kubectl on PATH.");
        }

        await foreach (var line in KubernetesLogs.ReadAsync(
                           Kubectl(cfg), KubernetesManifestGenerator.NamespaceFor(cfg, query.Service), query, ct))
        {
            yield return line;
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    private const string NamespaceKey = "namespace";
    private const string RolloutRevisionKey = "rolloutRevision";
    private const string ReplicasKey = "replicas";

    /// <summary>Set when this rollout's version of the service is autoscaled, so its number of pods can change at any moment.</summary>
    private const string AutoscaledKey = "autoscaled";

    private async Task<KubectlRunner> RequireKubectlAsync(KubernetesTargetConfig cfg, CancellationToken ct)
        => await KubectlAvailableAsync(ct)
            ? Kubectl(cfg)
            : throw new InvalidOperationException(
                "Health-gated rollouts on Kubernetes need kubectl on PATH. Install it, or deploy with --no-health-gate.");

    private async Task<KubernetesServiceManifest> FindServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, KubernetesTargetConfig cfg, string service, CancellationToken ct)
        => (await _generator.GenerateAsync(manifest, config, cfg, ct)).FirstOrDefault(s => s.ServiceName == service)
           ?? throw new InvalidOperationException($"'{service}' is not a Kubernetes service in this manifest.");

    /// <summary>
    /// Records the Deployment's generation, rollout revision and replica count (in the journal),
    /// the versions of its Vault or Key Vault secrets (in the journal), and its ConfigMap and Secret
    /// (in memory, and as copies in the cluster).
    /// </summary>
    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var svc = await FindServiceAsync(manifest, config, cfg, service, ct);
        var kubectl = await RequireKubectlAsync(cfg, ct);

        var json = await kubectl.GetDeploymentJsonAsync(service, svc.Namespace, ct);

        var configMap = await kubectl.GetConfigMapDataAsync(svc.Namespace, $"{service}-config", ct);
        IReadOnlyDictionary<string, SensitiveValue>? secret = null;
        var secretCaptured = false;
        if (svc.HasSecret && !svc.UsesKeyVaultCsi)
        {
            try
            {
                secret = await kubectl.GetSecretDataAsync(svc.Namespace, KubernetesManifestGenerator.SecretName(svc), ct);
                secretCaptured = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not read the Secret of {Name} ({Message}); a rollback will not restore it.",
                    service, ex.Message);
            }
        }

        _configBefore[$"{svc.Namespace}/{service}"] = new CapturedConfig(configMap, secretCaptured, secret);

        if (json is null)
        {
            return new ServiceSnapshot
            {
                ServiceName = service, Existed = false, Data = new Dictionary<string, string> { [NamespaceKey] = svc.Namespace }
            };
        }

        var status = KubernetesDeploymentStatus.Parse(json);
        var data = new Dictionary<string, string>
        {
            [NamespaceKey] = svc.Namespace,
            [ReplicasKey] = status.SpecReplicas.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (svc.Autoscaler is not null)
        {
            data[AutoscaledKey] = "true";
        }

        if (status.RolloutRevision is { } rev)
        {
            data[RolloutRevisionKey] = rev.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        await BackUpConfigAsync(kubectl, svc.Namespace, service, status.Generation, configMap, secretCaptured, secret, data, ct);
        await CaptureSecretVersionsAsync(svc, config, data, ct);

        return new ServiceSnapshot
        {
            ServiceName = service,
            Existed = true,
            Revision = status.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Data = data
        };
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var svc = await FindServiceAsync(manifest, config, cfg, service, ct);
        var kubectl = await RequireKubectlAsync(cfg, ct);

        var svcDir = Path.Combine(outputDirectory, service);
        if (!Directory.Exists(svcDir))
        {
            return new AppliedRevision
            {
                ServiceName = service, Success = false,
                Error = $"Artifact directory not found: {svcDir}. Run 'deployify plan' first."
            };
        }

        try
        {
            await EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
            var secretsChanged = await SyncSecretsAsync(svc, config, kubectl, ct);
            var inlineBefore = await InlineSecretVersionAsync(svc, kubectl, ct);
            var pods = await KubernetesAutoscaler.BeforeApplyAsync(kubectl, svc, ct);
            var (ok, output) = await kubectl.ApplyDirectoryAsync(svcDir, ct, KubernetesOwnedSecret.InlineStep(svc, kubectl));
            if (!ok)
            {
                return new AppliedRevision { ServiceName = service, Success = false, Error = output.Trim() };
            }

            secretsChanged |= await InlineSecretChangedAsync(svc, kubectl, inlineBefore, ct);

            if (secretsChanged && await kubectl.RolloutRestartAsync(service, svc.Namespace, ct) is { } reason)
            {
                logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted: {Reason}", service, reason);
            }

            await KubernetesAutoscaler.KeepPodsAsync(kubectl, svc, pods, ct);
            await PruneStaleAsync(kubectl, svc, Directory.GetFiles(svcDir, "*.yaml"), cfg, ct);

            if (await CheckAdmissionAsync(kubectl, svc, ct) is { } refused)
            {
                return new AppliedRevision { ServiceName = service, Success = false, Error = refused };
            }

            // Read back after the restart, which bumps the generation once more.
            var json = await kubectl.GetDeploymentJsonAsync(service, svc.Namespace, ct)
                       ?? throw new InvalidOperationException($"Deployment {svc.Namespace}/{service} is missing after apply.");
            return new AppliedRevision
            {
                ServiceName = service,
                Success = true,
                Revision = KubernetesDeploymentStatus.Parse(json).Revision(svc.Autoscaler is not null)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
        }
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlAsync(cfg, ct);
        var json = await kubectl.GetDeploymentJsonAsync(service, KubernetesManifestGenerator.NamespaceFor(cfg, service), ct);
        return KubernetesRolloutHealth.Evaluate(
            json is null ? null : KubernetesDeploymentStatus.Parse(json), revision);
    }

    /// <summary>
    /// Puts the ConfigMap and secrets back first (so the restored pods read the old values), then
    /// rolls the pod template back with <c>kubectl rollout undo</c> and restores the replica
    /// count. A Deployment this rollout created is scaled to zero.
    /// </summary>
    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlAsync(cfg, ct);
        var service = snapshot.ServiceName;
        var ns = snapshot.Data.TryGetValue(NamespaceKey, out var n) ? n : KubernetesManifestGenerator.NamespaceFor(cfg, service);

        // Traffic back to the service's own pods first, then any canary or preview goes.
        await KubernetesTrafficShifter.RemoveCandidatesAsync(kubectl, ns, service, ct);
        await DeleteVaultCandidateAsync(config, cfg, service, ct);
        _restartOnPromote.TryRemove($"{ns}/{service}", out _);
        await RestoreConfigAsync(kubectl, ns, snapshot, ct);
        // Vault and Key Vault values too, before any pod starts again on the old version.
        var secretsRestored = await RestoreSecretVersionsAsync(config, cfg, snapshot, ct);

        var json = await kubectl.GetDeploymentJsonAsync(service, ns, ct);
        if (snapshot is not { Existed: true, Revision: { } revision })
        {
            if (json is not null)
            {
                await kubectl.ScaleDeploymentAsync(service, ns, 0, ct);
                logger.LogInformation("Scaled new deployment {Namespace}/{Name} to zero.", ns, service);
            }

            return null;
        }

        if (json is null)
        {
            throw new InvalidOperationException($"Deployment {ns}/{service} no longer exists, so it can't be rolled back.");
        }

        var autoscaled = snapshot.Data.ContainsKey(AutoscaledKey);
        var current = KubernetesDeploymentStatus.Parse(json);
        if (current.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) == revision)
        {
            return revision; // the rollout never changed the deployment
        }

        if (snapshot.Data.TryGetValue(RolloutRevisionKey, out var raw) &&
            long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var toRevision) &&
            current.RolloutRevision != toRevision)
        {
            await kubectl.RolloutUndoAsync(service, ns, toRevision, ct);
            secretsRestored = false; // the undo replaces every pod
        }

        if (snapshot.Data.TryGetValue(ReplicasKey, out var rawReplicas) &&
            int.TryParse(rawReplicas, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var replicas) &&
            (autoscaled ? replicas > current.SpecReplicas : replicas != current.SpecReplicas))
        {
            // The autoscaler may have added pods since, which the load needs: those stay.
            await kubectl.ScaleDeploymentAsync(service, ns, replicas, ct);
        }

        // The pods kept their template, so nothing replaced them: restart them to read the restored values.
        if (secretsRestored && await kubectl.RolloutRestartAsync(service, ns, ct) is { } reason)
        {
            logger.LogWarning("The secrets of {Name} were restored but its pods could not be restarted: {Reason}", service, reason);
        }

        var after = await kubectl.GetDeploymentJsonAsync(service, ns, ct)
                    ?? throw new InvalidOperationException($"Deployment {ns}/{service} disappeared during the rollback.");
        var restored = KubernetesDeploymentStatus.Parse(after);
        logger.LogInformation("Rolled {Namespace}/{Name} back (generation {Generation}).", ns, service, restored.Generation);
        return restored.Revision(autoscaled);
    }

    private const string ConfigBackupKey = "configBackup";
    private const string SecretBackupKey = "secretBackup";
    private const string RollbackOfLabel = "deployify/rollback-of";

    /// <summary>Copies kept per service and kind; older ones are deleted when a new one is written.</summary>
    internal const int BackupsKept = 5;

    /// <summary>
    /// Keeps a copy of the ConfigMap and Secret in the service's own namespace
    /// (<c>{service}-config-rollback-g{generation}</c>, <c>{service}-secrets-rollback-g{generation}</c>),
    /// so a rollback in a later process can restore them. The journal records only their names.
    /// A copy that can't be written is skipped with a warning.
    /// </summary>
    private async Task BackUpConfigAsync(
        KubectlRunner kubectl, string ns, string service, long generation,
        Dictionary<string, string>? configMap, bool secretCaptured, IReadOnlyDictionary<string, SensitiveValue>? secret,
        Dictionary<string, string> data, CancellationToken ct)
    {
        var gen = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var labels = new Dictionary<string, string> { [RollbackOfLabel] = service, ["app.kubernetes.io/managed-by"] = "deployify" };
        try
        {
            if (configMap is not null)
            {
                var name = $"{service}-config-rollback-g{gen}";
                await kubectl.ServerSideApplyAsync(KubernetesRolloutHealth.ConfigMapJson(ns, name, configMap, labels), ct);
                data[ConfigBackupKey] = name;
                await PruneAsync(kubectl, "configmap", ns, service, ct);
            }

            if (secretCaptured && secret is not null)
            {
                data[SecretBackupKey] = await WriteSecretBackupAsync(kubectl, ns, service, generation, secret, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not keep a copy of the config of {Name} ({Message}); only a rollback in this run " +
                              "will restore it.", service, ex.Message);
        }
    }

    /// <summary>
    /// Keeps a copy of the service's <c>{service}-secrets</c> values as they were before a rollout, as
    /// <c>{service}-secrets-rollback-g{generation}</c> in its namespace, and records the copy's name (never
    /// a value) in the snapshot's <paramref name="data"/>, so a rollback in a later process can put them
    /// back. The Helm, Argo CD and Flux targets keep their out-of-band Secret the same way. Without a
    /// Deployment to take the <paramref name="generation"/> from (null), the copy is numbered by the time
    /// instead: the number only has to be new, and orders the copies for pruning. A copy that can't be
    /// written is skipped with a warning.
    /// </summary>
    internal async Task BackUpSecretAsync(
        KubectlRunner kubectl, string ns, string service, long? generation, IReadOnlyDictionary<string, SensitiveValue> secret,
        Dictionary<string, string> data, CancellationToken ct)
    {
        try
        {
            data[SecretBackupKey] = await WriteSecretBackupAsync(
                kubectl, ns, service, generation ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(), secret, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not keep a copy of the Secret of {Name} ({Message}); only a rollback in this run " +
                              "will restore it.", service, ex.Message);
        }
    }

    private static async Task<string> WriteSecretBackupAsync(
        KubectlRunner kubectl, string ns, string service, long generation, IReadOnlyDictionary<string, SensitiveValue> secret,
        CancellationToken ct)
    {
        var name = $"{service}-secrets-rollback-g{generation.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var labels = new Dictionary<string, string> { [RollbackOfLabel] = service, ["app.kubernetes.io/managed-by"] = "deployify" };
        await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(ns, name, secret, labels), ct);
        await PruneAsync(kubectl, "secret", ns, service, ct);
        return name;
    }

    /// <summary>
    /// The values of the Secret copy <see cref="BackUpSecretAsync"/> recorded in <paramref name="snapshot"/>,
    /// or null when it recorded none. Throws when the copy is gone, rather than restore nothing.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, SensitiveValue>?> ReadSecretBackupAsync(
        KubectlRunner kubectl, string ns, ServiceSnapshot snapshot, CancellationToken ct)
        => snapshot.Data.TryGetValue(SecretBackupKey, out var name)
            ? await kubectl.GetSecretDataAsync(ns, name, ct)
              ?? throw new InvalidOperationException($"The copy {ns}/{name} is gone, so the Secret can't be restored.")
            : null;

    /// <summary>
    /// After an apply: deletes what the service no longer generates (see <see cref="KubernetesPruner"/>),
    /// such as an Ingress after its endpoint stopped being external.
    /// </summary>
    internal async Task PruneStaleAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, IEnumerable<string> files, KubernetesTargetConfig cfg, CancellationToken ct)
    {
        foreach (var obj in await KubernetesPruner.PruneAsync(kubectl, svc, files, cfg, ct))
        {
            logger.LogInformation("Removed {Object} from {Namespace}: {Service} no longer has it.", obj, svc.Namespace, svc.ServiceName);
        }
    }

    private static async Task PruneAsync(KubectlRunner kubectl, string kind, string ns, string service, CancellationToken ct)
    {
        var names = await kubectl.ListNamesAsync(kind, ns, $"{RollbackOfLabel}={service}", ct);
        foreach (var old in names
                     .OrderByDescending(n => long.TryParse(n[(n.LastIndexOf("-g", StringComparison.Ordinal) + 2)..],
                         System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : -1)
                     .Skip(BackupsKept))
        {
            await kubectl.DeleteAsync(kind, ns, old, ct);
        }
    }

    private async Task RestoreConfigAsync(
        KubectlRunner kubectl, string ns, ServiceSnapshot snapshot, CancellationToken ct)
    {
        var service = snapshot.ServiceName;
        if (!_configBefore.TryGetValue($"{ns}/{service}", out var before))
        {
            // A rollback from a later process: read the copies kept in the cluster.
            Dictionary<string, string>? configMap = null;
            IReadOnlyDictionary<string, SensitiveValue>? secret = null;
            if (snapshot.Data.TryGetValue(ConfigBackupKey, out var configBackup))
            {
                configMap = await kubectl.GetConfigMapDataAsync(ns, configBackup, ct)
                            ?? throw new InvalidOperationException($"The copy {ns}/{configBackup} is gone, so the ConfigMap can't be restored.");
            }

            secret = await ReadSecretBackupAsync(kubectl, ns, snapshot, ct);

            if (configMap is null && secret is null)
            {
                return; // nothing was captured
            }

            before = new CapturedConfig(configMap, secret is not null, secret);
        }

        var configMapName = $"{service}-config";
        if (before.ConfigMap is { } oldData)
        {
            var now = await kubectl.GetConfigMapDataAsync(ns, configMapName, ct);
            if (now is null || !SameData(oldData, now))
            {
                await kubectl.ServerSideApplyAsync(KubernetesRolloutHealth.ConfigMapJson(ns, configMapName, oldData), ct);
                logger.LogInformation("Restored ConfigMap {Namespace}/{Name}.", ns, configMapName);
            }
        }

        if (before is { SecretCaptured: true, Secret: { } oldSecret })
        {
            var secretName = $"{service}-secrets";
            var now = await kubectl.GetSecretDataAsync(ns, secretName, ct);
            if (now is null || !SameSecret(oldSecret, now))
            {
                await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(ns, secretName, oldSecret,
                    new Dictionary<string, string> { ["app"] = service }), ct);
                logger.LogInformation("Restored Secret {Namespace}/{Name}.", ns, secretName);
            }
        }
    }

    private static bool SameData(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static bool SameSecret(IReadOnlyDictionary<string, SensitiveValue> a, IReadOnlyDictionary<string, SensitiveValue> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v.Reveal() == kv.Value.Reveal());

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(false);

    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
        => await KubectlAvailableAsync(ct) ? null : "kubectl is not installed (the API fallback can't watch rollouts)";

    // ── Canary and blue-green ─────────────────────────────────────────────────

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    /// <summary>A canary's share follows from its number of pods; see <see cref="KubernetesTrafficShifter"/>.</summary>
    public TrafficPrecision Precision => TrafficPrecision.Instances;

    /// <summary>
    /// A canary or preview runs next to the service's own pods: with a writable volume both would
    /// write to the same files, and a ReadWriteOnce claim can't even be mounted by both on two nodes.
    /// </summary>
    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
    {
        var svc = await FindServiceAsync(manifest, config, GetConfig(config), service, ct);
        return svc.HasWritableVolume
            ? $"it has a volume ({string.Join(", ", svc.Volumes.Where(v => !v.ReadOnly).Select(v => v.Name))}), " +
              "and the new version would run next to the old one, both writing to it"
            : null;
    }

    public async Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var svc = await FindServiceAsync(manifest, config, cfg, service, ct);
        var kubectl = await RequireKubectlAsync(cfg, ct);
        try
        {
            await EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
            await KubernetesTrafficShifter.RemoveCandidatesAsync(kubectl, svc.Namespace, service, ct);
            var candidateSecret = await PrepareCandidateSecretsAsync(svc, config, kubectl, ct);
            return await _shifter.StartAsync(kubectl, svc, strategy, candidateSecret, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// Puts the new secret values where only the candidate reads them, so the service's running pods
    /// keep theirs until promotion, and an aborted rollout leaves them as they were:
    /// <list type="bullet">
    /// <item>Kubernetes Secret backends and inline secrets: a copy of the Secret, <c>{service}-secrets-candidate</c>,
    /// whose name is returned so the candidate's Deployment refers to it;</item>
    /// <item>the Vault agent: <see cref="KubernetesServiceManifest.VaultCandidatePath"/>, which
    /// <paramref name="svc"/> is pointed at, so the candidate's agent renders it;</item>
    /// <item>Key Vault: the vault itself, as before. The CSI driver keeps one Secret per service, so the
    /// running pods read the new values if they restart before promotion.</item>
    /// </list>
    /// The service's own secrets are written at promotion (<see cref="PromoteAsync"/>).
    /// </summary>
    internal async Task<string?> PrepareCandidateSecretsAsync(
        KubernetesServiceManifest svc, EnvironmentConfig config, KubectlRunner kubectl, CancellationToken ct)
    {
        // The candidate pulls the same image with the same login.
        if (svc.RegistrySecret is { } registry)
        {
            await SyncRegistrySecretAsync(svc, registry, kubectl, ct);
        }

        if (!svc.HasSecret)
        {
            return null;
        }

        var name = KubernetesTrafficShifter.CandidateSecretName(svc.ServiceName);
        var labels = new Dictionary<string, string>
        {
            ["app"] = svc.ServiceName,
            [Manifests.CandidateManifests.CandidateOfLabel] = svc.ServiceName
        };

        if (svc.UsesKeyVaultCsi)
        {
            if (await SyncSecretsAsync(svc, config, kubectl, ct))
            {
                _restartOnPromote[$"{svc.Namespace}/{svc.ServiceName}"] = true;
            }

            return null;
        }

        if (svc.UsesVaultAgent)
        {
            var vault = config.Secrets.Vault;
            using var client = VaultClientFactory(vault);
            await client.WriteKvAsync(svc.VaultMount, svc.VaultCandidatePath!, svc.SecretData, ct: ct);
            if (vault.ManageAuth)
            {
                await WriteVaultAuthAsync(client, vault, svc, ct);
            }

            svc.VaultPath = svc.VaultCandidatePath;
            return null;
        }

        if (svc.UsesSecretRefs)
        {
            await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(svc.Namespace, name, svc.SecretData, labels), ct);
            return name;
        }

        if (svc.WritesSecretManifest)
        {
            var candidateLabels = KubernetesOwnedSecret.Labels(svc);
            candidateLabels[Manifests.CandidateManifests.CandidateOfLabel] = svc.ServiceName;
            await kubectl.ServerSideApplyAsync(
                KubernetesSecretManifest.Build(svc.Namespace, name, KubernetesOwnedSecret.InlineValues(svc), candidateLabels), ct);
            return name;
        }

        return null;
    }

    /// <summary>The Vault policy (the service's path and its candidate path) and the Kubernetes auth role of a service.</summary>
    private static async Task WriteVaultAuthAsync(VaultClient client, VaultConfig vault, KubernetesServiceManifest svc, CancellationToken ct)
    {
        await client.WritePolicyAsync(svc.VaultRole!, VaultPolicy.ReadOnly(svc.VaultKvApiPath!, svc.VaultCandidateKvApiPath!), ct);
        await client.WriteKubernetesRoleAsync(vault.AuthMount, svc.VaultRole!, svc.ServiceName, svc.Namespace, [svc.VaultRole!], ct);
    }

    /// <summary>Services whose secrets reached their running pods' backend at the candidate's start (Key Vault); they restart at promotion.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _restartOnPromote = new();

    /// <summary>True (once) when the service's pods must restart at promotion: see PrepareCandidateSecretsAsync.</summary>
    internal bool TakeRestartOnPromote(string ns, string service) => _restartOnPromote.TryRemove($"{ns}/{service}", out _);

    /// <summary>Deletes the candidate's Vault entry, which a rollout that ended (either way) no longer needs.</summary>
    internal async Task DeleteVaultCandidateAsync(EnvironmentConfig config, KubernetesTargetConfig cfg, string service, CancellationToken ct)
    {
        if (config.Secrets.Backend != SecretBackendType.Vault)
        {
            return;
        }

        var vault = config.Secrets.Vault;
        try
        {
            using var client = VaultClientFactory(vault);
            await client.DeleteKvAsync(vault.Mount, $"{KubernetesManifestGenerator.VaultServicePath(vault, cfg, service)}/_candidate", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not delete the candidate secrets of {Name} from Vault: {Message}", service, ex.Message);
        }
    }

    public async Task<HealthObservation> ObserveCandidateAsync(
        EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return await KubernetesTrafficShifter.ObserveAsync(
            await RequireKubectlAsync(cfg, ct), KubernetesManifestGenerator.NamespaceFor(cfg, service), candidate, ct);
    }

    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return await _shifter.ShiftAsync(
            await RequireKubectlAsync(cfg, ct), KubernetesManifestGenerator.NamespaceFor(cfg, service), service, candidate, percent, ct);
    }

    /// <summary>
    /// Applies the service's generated manifests, so its own Deployment rolls out the new version.
    /// For blue-green the Service is left on the preview's pods until <see cref="FinishAsync"/>, so
    /// no request reaches a half-updated Deployment.
    /// </summary>
    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlAsync(cfg, ct);
        var ns = KubernetesManifestGenerator.NamespaceFor(cfg, service);
        var svcDir = Path.Combine(outputDirectory, service);
        if (!Directory.Exists(svcDir))
        {
            throw new InvalidOperationException($"Artifact directory not found: {svcDir}. Run 'deployify plan' first.");
        }

        // The service's own secrets only now: until promotion its running pods kept the old values, and
        // the candidate read the new ones from its own copy (see PrepareCandidateSecretsAsync).
        var svc = await FindServiceAsync(manifest, config, cfg, service, ct);
        var secretsChanged = await SyncSecretsAsync(svc, config, kubectl, ct);
        var inlineBefore = await InlineSecretVersionAsync(svc, kubectl, ct);

        // A preview takes all traffic until the switch back, while the autoscaler sees the service's own pods idle: they need to be
        // as many as the preview's by then.
        var pods = await KubernetesAutoscaler.BeforeApplyAsync(kubectl, svc, ct);
        if (svc.Autoscaler is not null && KubernetesTrafficShifter.IsPreview(service, candidate) &&
            await kubectl.GetDeploymentJsonAsync(candidate, ns, ct) is { } preview)
        {
            pods = Math.Max(pods, KubernetesDeploymentStatus.Parse(preview).SpecReplicas);
        }

        var serviceFile = Path.Combine(svcDir, "service.yaml");
        var files = Directory.GetFiles(svcDir, "*.yaml", SearchOption.AllDirectories)
            .Where(f => !KubernetesTrafficShifter.IsPreview(service, candidate) || f != serviceFile)
            .ToList();
        var (ok, output) = await kubectl.ApplyFilesAsync(files, ct, KubernetesOwnedSecret.InlineStep(svc, kubectl));
        if (!ok)
        {
            throw new InvalidOperationException(output.Trim());
        }

        secretsChanged |= await InlineSecretChangedAsync(svc, kubectl, inlineBefore, ct);

        if (KubernetesTrafficShifter.IsPreview(service, candidate) && File.Exists(serviceFile))
        {
            _serviceFileAfterSwitch[$"{ns}/{service}"] = serviceFile;
        }

        await KubernetesAutoscaler.KeepPodsAsync(kubectl, svc, pods, ct);
        // Against every generated file, the held-back Service included; candidates keep their own label.
        await PruneStaleAsync(kubectl, svc, Directory.GetFiles(svcDir, "*.yaml"), cfg, ct);

        if (await CheckAdmissionAsync(kubectl, svc, ct) is { } refused)
        {
            throw new InvalidOperationException(refused);
        }

        secretsChanged |= _restartOnPromote.TryRemove($"{ns}/{service}", out _);
        if (secretsChanged && await kubectl.RolloutRestartAsync(service, ns, ct) is { } reason)
        {
            logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted: {Reason}", service, reason);
        }

        var json = await kubectl.GetDeploymentJsonAsync(service, ns, ct)
                   ?? throw new InvalidOperationException($"Deployment {ns}/{service} is missing after apply.");
        return KubernetesDeploymentStatus.Parse(json).Revision(svc.Autoscaler is not null);
    }

    /// <summary>
    /// Points traffic back at the service's own pods, now on the new version: for blue-green by
    /// applying the generated Service (which also brings any port change), then deletes the candidate.
    /// </summary>
    public async Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var kubectl = await RequireKubectlAsync(cfg, ct);
        var ns = KubernetesManifestGenerator.NamespaceFor(cfg, service);
        if (_serviceFileAfterSwitch.TryRemove($"{ns}/{service}", out var serviceFile))
        {
            var (ok, output) = await kubectl.ApplyFilesAsync([serviceFile], ct);
            if (!ok)
            {
                throw new InvalidOperationException($"the Service could not be switched back: {output.Trim()}");
            }
        }

        await _shifter.FinishAsync(kubectl, ns, service, ct);
        await DeleteVaultCandidateAsync(config, cfg, service, ct);
    }

    private async Task<DeploymentResult> ApplyViaApiAsync(
        KubernetesServiceManifest svc, IEnumerable<string> files, KubernetesTargetConfig kubernetesConfig,
        EnvironmentConfig config, CancellationToken ct)
    {
        using var api = await KubernetesApiClient.CreateAsync(kubernetesConfig, logger, ct);
        await EnsureNamespaceIsFreeAsync(svc, api, ct);
        var secretsChanged = await SyncSecretsAsync(svc, config, api, ct);
        var inlineBefore = await InlineSecretVersionAsync(svc, api, ct);

        // The Namespace first, as ApplyDirectoryAsync does: everything else is created inside it.
        // An inline Secret goes in next, server-side and not from secret.yaml (see KubernetesOwnedSecret).
        var inlineSecret = KubernetesOwnedSecret.InlineStep(svc, api);
        foreach (var file in files
                     .Where(f => inlineSecret is null || Path.GetFileName(f) != KubernetesManifestGenerator.SecretFileName)
                     .OrderBy(f => Path.GetFileName(f) == "namespace.yaml" ? 0 : 1).ThenBy(f => f, StringComparer.Ordinal))
        {
            if (inlineSecret is not null && Path.GetFileName(file) != "namespace.yaml")
            {
                if (await ApplyInlineViaApiAsync(svc, inlineSecret, ct) is { } failed)
                {
                    return failed;
                }

                inlineSecret = null;
            }

            var yaml = await File.ReadAllTextAsync(file, ct);
            var (kind, apiVersion, name, ns) = ExtractMeta(yaml);
            var (ok, error) = await api.ApplyAsync(kind, apiVersion, ns ?? svc.Namespace, name, yaml, ct);
            if (!ok)
            {
                return new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = error };
            }
        }

        if (inlineSecret is not null && await ApplyInlineViaApiAsync(svc, inlineSecret, ct) is { } last)
        {
            return last;
        }

        if (secretsChanged || await InlineSecretChangedAsync(svc, api, inlineBefore, ct))
        {
            logger.LogWarning("Secrets of {Name} changed. Restart its pods to pick them up: kubectl rollout restart " +
                              "deployment/{Name} -n {Namespace}", svc.ServiceName, svc.ServiceName, svc.Namespace);
        }

        return new DeploymentResult { ServiceName = svc.ServiceName, DeploymentId = $"ns/{svc.Namespace}", Success = true };
    }

    /// <summary>The failure to report when the API fallback couldn't apply an inline Secret, or null.</summary>
    private static async Task<DeploymentResult?> ApplyInlineViaApiAsync(
        KubernetesServiceManifest svc, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        try
        {
            await step(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = ex.Message };
        }
    }

    /// <summary>
    /// The resource version of the service's inline Secret (secret.yaml), or null with another backend
    /// or before the Secret exists. The apply brings inline values with the other manifests, so comparing
    /// this before and after it is how Deployify knows they changed and the pods must restart.
    /// </summary>
    internal static Task<string?> InlineSecretVersionAsync(KubernetesServiceManifest svc, IKubernetesSecretClient cluster, CancellationToken ct)
        => svc.WritesSecretManifest
            ? cluster.GetResourceVersionAsync("secret", svc.Namespace, KubernetesManifestGenerator.SecretName(svc), ct)
            : Task.FromResult<string?>(null);

    /// <summary>True when an inline Secret that existed before the apply (<paramref name="before"/>) has a new version now.</summary>
    internal static async Task<bool> InlineSecretChangedAsync(
        KubernetesServiceManifest svc, IKubernetesSecretClient cluster, string? before, CancellationToken ct)
        => before is not null && await InlineSecretVersionAsync(svc, cluster, ct) != before;

    private static (string Kind, string ApiVersion, string Name, string? Ns) ExtractMeta(string yaml)
        => Manifests.KubernetesYaml.ReadMetadata(yaml);

    /// <summary>Why the service isn't reachable from outside although it was applied: OpenShift or the Gateway refused its route. Null when it is.</summary>
    internal async Task<string?> CheckAdmissionAsync(KubectlRunner kubectl, KubernetesServiceManifest svc, CancellationToken ct)
        => await KubernetesRouteAdmission.CheckAsync(kubectl, svc, logger, RoutePollDelay, ct)
           ?? await KubernetesHttpRouteAdmission.CheckAsync(kubectl, svc, logger, RoutePollDelay, ct);

    private static string OrNone(string quantity) => quantity.Length == 0 ? "none" : quantity;

    internal static KubernetesTargetConfig GetConfig(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue("kubernetes", out var raw) && raw is JsonElement el
            ? el.Deserialize<KubernetesTargetConfig>(TargetConfigJsonOptions.Default) ?? new KubernetesTargetConfig()
            : new KubernetesTargetConfig();
        cfg.EnvironmentName = config.Name;
        cfg.OnOpenShift = config.Target == DeploymentTargetType.OpenShift;
        return cfg;
    }
}
