using System;
using System.Collections.Generic;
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

    public async Task<IReadOnlyList<KubernetesServiceManifest>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        KubernetesTargetConfig kubernetesConfig, CancellationToken ct = default)
    {
        // Read up front, so a typo fails even for an app with no service to probe.
        var healthCheckType = HealthCheckTypes.Parse(kubernetesConfig.HealthCheckType);
        foreach (var (name, path) in new[] { ("healthCheckPath", kubernetesConfig.HealthCheckPath), ("healthCheckLivenessPath", kubernetesConfig.HealthCheckLivenessPath) })
        {
            if (path is not null && !path.StartsWith('/'))
            {
                throw new FormatException($"{name} must start with '/', not '{path}'.");
            }
        }

        KubernetesNames.Check(config, kubernetesConfig, manifest.Resources.Where(r => r.Value.IsDeployable).Select(r => r.Key));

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
            if (config.Secrets.Backend == SecretBackendType.KubernetesSecret &&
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
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                Replicas = Replicas(name, overrides?.Count, kubernetesConfig.DefaultReplicas, volumes),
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

            if (resource.Bindings is not null)
            {
                var portNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (label, binding) in resource.Bindings)
                {
                    svc.Ports.Add(new KubernetesPort
                    {
                        Name = KubernetesNames.PortName(label, portNames),
                        ContainerPort = ports[(name, label)],
                        Protocol = binding.Protocol?.ToUpperInvariant() == "UDP" ? "UDP" : "TCP",
                        IsHttp = binding.IsHttp,
                        IsExternal = binding.IsExternal,
                        Scheme = binding.Scheme
                    });
                }
            }

            // Ingress — only for an external HTTP binding when a base domain is configured
            var externalHttp = resource.Bindings?.Any(b => b.Value.IsHttp && b.Value.IsExternal) == true;
            if (kubernetesConfig.Routes is { Enabled: true } routes)
            {
                // A Route needs no domain: OpenShift assigns a host under the cluster's apps domain.
                if (externalHttp)
                {
                    var domain = string.IsNullOrWhiteSpace(routes.BaseDomain) ? kubernetesConfig.IngressBaseDomain : routes.BaseDomain.Trim();
                    svc.HasRoute = true;
                    svc.RouteHost = string.IsNullOrWhiteSpace(domain) ? null : $"{HostLabel(kubernetesConfig, name)}.{domain}";
                    svc.RouteTermination = RouteTermination(routes.Termination);
                    svc.RouteInsecurePolicy = RouteInsecurePolicy(routes.InsecureEdgeTerminationPolicy);
                }
            }
            else if (kubernetesConfig.GenerateIngress && externalHttp && kubernetesConfig.IngressBaseDomain is not null)
            {
                svc.HasIngress = true;
                svc.IngressHost = $"{HostLabel(kubernetesConfig, name)}.{kubernetesConfig.IngressBaseDomain}";
                ApplyIngressSettings(svc, kubernetesConfig);
            }

            svc.RestrictedPodSecurity = kubernetesConfig.RestrictedPodSecurity == true;

            if (resource.HasDaprSidecar)
            {
                svc.DaprEnabled = true;
                svc.DaprAppId = resource.DaprAppId ?? name;
                svc.DaprAppPort = resource.HttpBinding is { } http ? ports[(name, http.Key)] : resource.DaprAppPort;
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

        Unresolved = [.. resolver.Unresolved];
        return results;
    }

    /// <summary>
    /// The Ingress's annotations and TLS from ingressAnnotations and ingressTls. With a ClusterIssuer,
    /// cert-manager's annotation makes it get the host a certificate and keep it in the Secret.
    /// </summary>
    private static void ApplyIngressSettings(KubernetesServiceManifest svc, KubernetesTargetConfig config)
    {
        svc.IngressAnnotations = new Dictionary<string, string>(config.IngressAnnotations ?? [], StringComparer.Ordinal);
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
    /// The service's replicas: its count, or the default, except that a service with a writable
    /// volume gets one unless its count says otherwise, and its count can't be more than one.
    /// </summary>
    private static int Replicas(string service, int? count, int defaultReplicas, IReadOnlyList<KubernetesVolume> volumes)
    {
        var writable = volumes.Where(v => !v.ReadOnly).Select(v => v.Name).ToList();
        if (writable.Count == 0)
        {
            return count ?? defaultReplicas;
        }

        if (count > 1)
        {
            throw new InvalidOperationException(
                $"'{service}' has a volume ({string.Join(", ", writable)}) and a count of {count}: its pods would share the " +
                "volume's files, which a database doesn't survive, and a ReadWriteOnce claim is only mounted on one node. " +
                $"Set serviceOverrides.{service}.count to 1.");
        }

        return count ?? 1;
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
    internal static string RouteTermination(string? value)
    {
        var termination = string.IsNullOrWhiteSpace(value) ? "edge" : value.Trim().ToLowerInvariant();
        return s_terminations.Contains(termination)
            ? termination
            : throw new InvalidOperationException(
                $"routes.termination '{value}' is not valid: use {string.Join(", ", s_terminations)}.");
    }

    /// <summary>routes.insecureEdgeTerminationPolicy, checked and in the API's spelling.</summary>
    internal static string RouteInsecurePolicy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Redirect";
        }

        return s_insecurePolicies.FirstOrDefault(p => p.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException(
                   $"routes.insecureEdgeTerminationPolicy '{value}' is not valid: use {string.Join(", ", s_insecurePolicies)}.");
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
        => $"{cfg.NamespacePrefix}-{service}";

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
