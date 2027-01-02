using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Deployify.Core.SecretBackends.Vault;
using Deployify.Yaml;

namespace Deployify.Target.Kubernetes.Manifests;

/// <summary>
/// Builds the Kubernetes objects of one service as typed models. <see cref="KubernetesYaml"/>
/// writes them; the Helm chart writer and the GitOps tree reuse the same models, so every way of
/// deploying a service produces the same objects.
/// </summary>
internal static class KubernetesManifestBuilder
{
    /// <summary>
    /// Every file of one service, in apply order: (file name, model). The model is a manifest
    /// object, or a string for a file that isn't a manifest (the Vault policy).
    /// </summary>
    public static IReadOnlyList<(string FileName, object Model)> Build(KubernetesServiceManifest svc)
    {
        // In a shared namespace (kubernetes.namespace) there's no Namespace of the service's own to write.
        var files = svc.SharedNamespace ? new List<(string, object)>() : new List<(string, object)> { ("namespace.yaml", Namespace(svc)) };

        if (svc.HasConfigMap)
        {
            files.Add(("configmap.yaml", ConfigMap(svc)));
        }

        if (svc.WritesSecretManifest)
        {
            files.Add((KubernetesManifestGenerator.SecretFileName, Secret(svc)));
        }

        // Vault: the pod logs in with its own service account, bound to a read-only policy.
        if (svc.NeedsServiceAccount)
        {
            files.Add(("serviceaccount.yaml", ServiceAccount(svc)));
        }

        if (svc.UsesVaultAgent)
        {
            // For reference (and for setting up roles by hand when manageAuth is off); kubectl ignores .hcl files.
            files.Add(("vault-policy.hcl", VaultPolicy.ReadOnly(svc.VaultKvApiPath!, svc.VaultCandidateKvApiPath!)));
        }

        // Key Vault: the CSI driver reads the secrets with the pod's identity and syncs them into a Secret.
        if (svc.UsesKeyVaultCsi)
        {
            files.Add(("secretproviderclass.yaml", SecretProviderClass(svc)));
        }

        files.Add(("deployment.yaml", Deployment(svc)));
        if (svc.Autoscaler is { } autoscaler)
        {
            files.Add((KubernetesAutoscaler.FileName, Autoscaler(svc, autoscaler)));
        }

        if (svc.HasService)
        {
            files.Add(("service.yaml", Service(svc)));
        }

        if (svc.HasRoute)
        {
            files.Add(("route.yaml", Route(svc)));
        }
        else if (svc.HasIngress)
        {
            files.Add(("ingress.yaml", Ingress(svc)));
        }

        foreach (var (name, hosts) in HttpRoutes(svc))
        {
            files.Add(($"{HttpRouteFilePrefix}{name[svc.ServiceName.Length..].Replace('.', '-')}.yaml", HttpRoute(svc, name, hosts)));
        }

        foreach (var volume in svc.Volumes)
        {
            files.Add((VolumeFileName(volume), Claim(svc, volume)));
        }

        return files;
    }

    /// <summary>
    /// The files of one run of a run-once job, in apply order: the service's namespace, config
    /// and secret objects as for a service, then a <c>batch/v1</c> Job named
    /// <paramref name="runName"/> in place of the Deployment (no Service, ingress or volume). The
    /// pod never restarts and has no probes; the Job gives up after <paramref name="timeout"/>
    /// and is deleted a day after it finishes.
    /// </summary>
    public static IReadOnlyList<(string FileName, object Model)> BuildJob(KubernetesServiceManifest svc, string runName, TimeSpan timeout)
    {
        svc.HealthCheckType = HealthCheckTypes.None;
        var files = Build(svc)
            .Where(f => f.FileName is not ("deployment.yaml" or "service.yaml" or "route.yaml" or "ingress.yaml" or "pvc.yaml" or KubernetesAutoscaler.FileName) &&
                        !f.FileName.StartsWith(HttpRouteFilePrefix, StringComparison.Ordinal))
            .ToList();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app"] = svc.ServiceName,
            [JobLabel] = svc.ServiceName
        };
        files.Add((JobFileName, new JobManifest
        {
            Metadata = new ObjectMeta
            {
                Name = runName,
                Namespace = svc.Namespace,
                Labels = JobLabels(svc, labels)
            },
            Spec = new JobSpec
            {
                ActiveDeadlineSeconds = (long)Math.Ceiling(timeout.TotalSeconds),
                TtlSecondsAfterFinished = 86400,
                Template = PodTemplate(svc, labels, restartPolicy: "Never", job: true)
            },
            Settings = svc.Settings
        }));
        return files;
    }

    private static Dictionary<string, string> JobLabels(KubernetesServiceManifest svc, Dictionary<string, string> podLabels)
    {
        var labels = new Dictionary<string, string>(podLabels, StringComparer.Ordinal) { ["app.kubernetes.io/managed-by"] = "deployify" };
        AddEnvironmentLabel(svc, labels);
        return labels;
    }

    /// <summary>The file of a volume's PersistentVolumeClaim.</summary>
    public static string VolumeFileName(KubernetesVolume volume) => $"{VolumeFilePrefix}{volume.ClaimName}.yaml";

    /// <summary>What every volume file's name starts with, so stale ones can be found.</summary>
    public const string VolumeFilePrefix = "volume-";

    /// <summary>The label on a job run and its pods: the job's name.</summary>
    public const string JobLabel = "deployify/job";

    public const string JobFileName = "job.yaml";

    private static List<T>? NullIfEmpty<T>(List<T> items) => items.Count > 0 ? items : null;

    /// <summary>The text of a file from <see cref="Build"/>.</summary>
    public static string ToText(object model) => model as string
        ?? (Overlay(model) is { } overlay ? YamlWriter.CamelCase.Serialize(model, overlay) : YamlWriter.CamelCase.Serialize(model));

    /// <summary>What lays the service's own settings over the object, or null when there is nothing to lay over it.</summary>
    internal static Action<YamlDotNet.RepresentationModel.YamlMappingNode>? Overlay(object model) => model switch
    {
        DeploymentManifest { Settings: { Count: > 0 } settings } => root => SettingsOverlay.Deployment(root, settings),
        JobManifest { Settings: { Count: > 0 } settings } => root => SettingsOverlay.Job(root, settings),
        _ => null
    };

    // ── Objects ───────────────────────────────────────────────────────────────

    private static Dictionary<string, string> AppLabels(KubernetesServiceManifest svc)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["app"] = svc.ServiceName,
            ["app.kubernetes.io/managed-by"] = "deployify"
        };
        AddEnvironmentLabel(svc, labels);
        return labels;
    }

    /// <summary>
    /// In a shared namespace, the environment's label (<see cref="KubernetesSharedNamespace.EnvironmentLabel"/>):
    /// what tells its objects from everyone else's there, Helm releases' included.
    /// </summary>
    private static void AddEnvironmentLabel(KubernetesServiceManifest svc, Dictionary<string, string> labels)
    {
        if (svc.SharedNamespace)
        {
            labels[KubernetesSharedNamespace.EnvironmentLabel] = KubernetesSharedNamespace.LabelValue(svc.EnvironmentName);
        }
    }

    private static ObjectMeta Meta(KubernetesServiceManifest svc, string? name = null, Dictionary<string, Quoted>? annotations = null) => new()
    {
        Name = name ?? svc.ServiceName,
        Namespace = svc.Namespace,
        Labels = AppLabels(svc),
        Annotations = annotations
    };

    private static NamespaceManifest Namespace(KubernetesServiceManifest svc) => new()
    {
        Metadata = new ObjectMeta
        {
            Name = svc.Namespace,
            // Who owns it follows from these: see KubernetesNamespaces.Owns.
            Labels = KubernetesNamespaces.Labels(svc.ServiceName)
        }
    };

    private static ConfigMapManifest ConfigMap(KubernetesServiceManifest svc) => new()
    {
        Metadata = Meta(svc, $"{svc.ServiceName}-config"),
        Data = svc.Env.ToDictionary(e => e.Key, e => new Quoted(e.Value), StringComparer.Ordinal)
    };

    /// <summary>
    /// Env vars that contain a secret parameter go in an Opaque Secret instead of the
    /// ConfigMap, so they are stored and access-controlled as secrets in the cluster.
    /// </summary>
    private static SecretManifest Secret(KubernetesServiceManifest svc) => new()
    {
        Metadata = Meta(svc, KubernetesManifestGenerator.SecretName(svc)),
        Data = svc.SecretEnv.ToDictionary(
            e => e.Key, e => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(e.Value.ToString())), StringComparer.Ordinal)
    };

    private static ServiceAccountManifest ServiceAccount(KubernetesServiceManifest svc) => new()
    {
        // Workload ID exchanges this ServiceAccount's token for one of the managed identity.
        Metadata = Meta(svc, annotations: UsesWorkloadIdentity(svc)
            ? new Dictionary<string, Quoted>(StringComparer.Ordinal)
            {
                ["azure.workload.identity/client-id"] = svc.KeyVault!.ClientId ?? "",
                ["azure.workload.identity/tenant-id"] = svc.KeyVault.TenantId ?? ""
            }
            : null)
    };

    private static bool UsesWorkloadIdentity(KubernetesServiceManifest svc)
        => svc.UsesKeyVaultCsi && svc.KeyVault!.KubernetesIdentity == KeyVaultKubernetesIdentity.WorkloadIdentity;

    /// <summary>
    /// A SecretProviderClass for the Azure provider: which vault secrets to mount (under their
    /// parameter id) and the Secret to sync them into, which the env vars reference.
    /// </summary>
    private static SecretProviderClassManifest SecretProviderClass(KubernetesServiceManifest svc)
    {
        var keyVault = svc.KeyVault!;
        var objects = svc.KeyVaultObjectNames.OrderBy(o => o.Key, StringComparer.Ordinal).ToList();

        var parameters = new Dictionary<string, Quoted>(StringComparer.Ordinal) { ["usePodIdentity"] = "false" };
        if (keyVault.KubernetesIdentity == KeyVaultKubernetesIdentity.VmManagedIdentity)
        {
            parameters["useVMManagedIdentity"] = "true";
            parameters["userAssignedIdentityID"] = keyVault.ClientId ?? "";
        }
        else
        {
            parameters["clientID"] = keyVault.ClientId ?? "";
        }

        parameters["keyvaultName"] = KeyVaultSecrets.VaultName(keyVault);
        parameters["tenantId"] = keyVault.TenantId ?? "";
        if (!string.IsNullOrWhiteSpace(keyVault.CloudName))
        {
            parameters["cloudName"] = keyVault.CloudName;
        }

        // The provider reads "objects" as a YAML document of its own.
        var list = new StringBuilder("array:");
        foreach (var (id, name) in objects)
        {
            list.Append("\n  - |\n")
                .Append($"    objectName: {name}\n")
                .Append("    objectType: secret\n")
                .Append($"    objectAlias: {id}");
        }

        parameters["objects"] = list.ToString();

        return new SecretProviderClassManifest
        {
            Metadata = Meta(svc, KubernetesManifestGenerator.SecretProviderClassName(svc)),
            Spec = new SecretProviderClassSpec
            {
                Provider = "azure",
                SecretObjects =
                [
                    new SecretObject
                    {
                        SecretName = KubernetesManifestGenerator.SecretName(svc),
                        Labels = new Dictionary<string, string>(StringComparer.Ordinal) { ["app"] = svc.ServiceName },
                        Data = [.. objects.Select(o => new SecretObjectData { ObjectName = o.Key, Key = o.Key })]
                    }
                ],
                Parameters = parameters
            }
        };
    }

    /// <summary>
    /// Pod-template annotations: Dapr sidecar, Vault agent, the hash of the ConfigMap, and when the GitOps
    /// targets last changed the secrets. A job's pod also names its own container as the default (so <c>kubectl logs job/…</c> reads
    /// it next to a sidecar), and has the Vault agent render the secrets once, as an init container: a
    /// sidecar agent would keep running, and the Job never finish.
    /// </summary>
    private static Dictionary<string, Quoted>? PodAnnotations(KubernetesServiceManifest svc, bool job = false)
    {
        var annotations = new Dictionary<string, Quoted>(StringComparer.Ordinal);
        if (job)
        {
            annotations["kubectl.kubernetes.io/default-container"] = svc.ServiceName;
        }

        if (!job && svc.SecretsUpdated is { } updated)
        {
            annotations[KubernetesServiceManifest.SecretsUpdatedAnnotation] = updated;
        }

        if (svc.DaprEnabled)
        {
            // The Dapr sidecar injector only reads dapr.io/* annotations. The sidecar's own
            // HTTP/gRPC ports are fixed by Dapr on Kubernetes (3500/50001).
            annotations["dapr.io/enabled"] = "true";
            annotations["dapr.io/app-id"] = svc.DaprAppId ?? svc.ServiceName;
            if (svc.DaprAppPort.HasValue)
            {
                annotations["dapr.io/app-port"] = svc.DaprAppPort.Value.ToString(CultureInfo.InvariantCulture);
            }

            if (svc.DaprAppProtocol is { } protocol)
            {
                annotations["dapr.io/app-protocol"] = protocol;
            }
        }

        if (svc.UsesVaultAgent)
        {
            var file = svc.VaultSecretsFileName;
            annotations["vault.hashicorp.com/agent-inject"] = "true";
            annotations["vault.hashicorp.com/role"] = svc.VaultRole!;
            if (job)
            {
                annotations["vault.hashicorp.com/agent-pre-populate-only"] = "true";
            }

            annotations[$"vault.hashicorp.com/agent-inject-secret-{file}"] = svc.VaultKvApiPath!;
            annotations[$"vault.hashicorp.com/agent-inject-template-{file}"] =
                VaultTemplate.JsonConfigFile(svc.VaultKvApiPath!, svc.SecretEnv).TrimEnd('\n');
            if (svc.SccAssignsUser && !svc.VaultAgentAnnotations.Keys.Any(k => VaultAgentUserAnnotations.Contains(k)))
            {
                // The injector runs its agent as UID 100 / GID 1000 unless told otherwise, which OpenShift's
                // restricted-v2 SCC refuses (each project has a UID range of its own), and the pod never starts.
                // Without a security context of the injector's, the SCC gives the agent the project's UID.
                annotations[VaultAgentSecurityContextAnnotation] = "false";
            }

            foreach (var (k, v) in svc.VaultAgentAnnotations.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                // A multi-line value is written as a |- block, which drops trailing newlines.
                annotations[k] = v.Contains('\n') ? v.TrimEnd('\n') : v;
            }
        }

        // A job run is a new Job every time, so it always starts with the current values.
        if (!job && svc.ConfigHash is { } configHash)
        {
            annotations[KubernetesServiceManifest.ConfigHashAnnotation] = configHash;
        }

        return annotations.Count > 0 ? annotations : null;
    }

    /// <summary>The first port a non-root process may bind, in the pod's network namespace.</summary>
    internal const string UnprivilegedPortStartSysctl = "net.ipv4.ip_unprivileged_port_start";

    /// <summary>Whether the Vault agent injector sets a security context (with a fixed UID) on its containers.</summary>
    internal const string VaultAgentSecurityContextAnnotation = "vault.hashicorp.com/agent-set-security-context";

    /// <summary>secrets.vault.agentAnnotations that choose the agent's user: with any of them, Deployify leaves it to them.</summary>
    private static readonly HashSet<string> VaultAgentUserAnnotations = new(StringComparer.Ordinal)
    {
        VaultAgentSecurityContextAnnotation,
        "vault.hashicorp.com/agent-run-as-user",
        "vault.hashicorp.com/agent-run-as-group",
        "vault.hashicorp.com/agent-run-as-same-user"
    };

    private static DeploymentManifest Deployment(KubernetesServiceManifest svc) => new()
    {
        Metadata = Meta(svc),
        Spec = new DeploymentSpec
        {
            Replicas = svc.Autoscaler is null ? svc.Replicas : null,
            // A ReadWriteOnce claim stays attached to the old pod's node until that pod is gone, and two
            // copies of a database must never write to the same files: replace the pod, don't overlap.
            Strategy = svc.HasWritableVolume ? new DeploymentStrategy { Type = "Recreate" } : null,
            Selector = new LabelSelector
            {
                MatchLabels = new Dictionary<string, string>(StringComparer.Ordinal) { ["app"] = svc.ServiceName }
            },
            Template = PodTemplate(svc, new Dictionary<string, string>(StringComparer.Ordinal) { ["app"] = svc.ServiceName })
        },
        Settings = svc.Settings
    };

    private static HorizontalPodAutoscalerManifest Autoscaler(KubernetesServiceManifest svc, KubernetesAutoscaler autoscaler)
    {
        // The autoscaler can't work out a pod's utilization when one of its containers has no request, and a sidecar's load
        // isn't the service's: with other containers in the pod, only the service's own counts.
        var alone = !svc.DaprEnabled && !svc.UsesVaultAgent &&
                    !svc.Settings.Any(s => s.Pod["containers"] is System.Text.Json.Nodes.JsonArray { Count: > 0 });
        return new HorizontalPodAutoscalerManifest
        {
            Metadata = Meta(svc),
            Spec = new HorizontalPodAutoscalerSpec
            {
                ScaleTargetRef = new ScaleTargetReference { Name = svc.ServiceName },
                MinReplicas = autoscaler.MinReplicas,
                MaxReplicas = autoscaler.MaxReplicas,
                Metrics = [.. new[] { Metric("cpu", autoscaler.CpuUtilization), Metric("memory", autoscaler.MemoryUtilization) }.OfType<MetricSpec>()]
            }
        };

        MetricSpec? Metric(string name, int? utilization)
        {
            if (utilization is not { } percent)
            {
                return null;
            }

            var target = new MetricTarget { AverageUtilization = percent };
            return alone
                ? new MetricSpec { Type = "Resource", Resource = new ResourceMetric { Name = name, Target = target } }
                : new MetricSpec
                {
                    Type = "ContainerResource",
                    ContainerResource = new ResourceMetric { Name = name, Container = svc.ServiceName, Target = target }
                };
        }
    }

    /// <summary>The pod of a service's Deployment, or of a job run (with <paramref name="restartPolicy"/> Never).</summary>
    private static PodTemplate PodTemplate(
        KubernetesServiceManifest svc, Dictionary<string, string> podLabels, string? restartPolicy = null, bool job = false)
    {
        // Lets the dashboard list Deployify's pods only, not every pod in the cluster with an app label.
        // Not in the selector, which can't change on an existing Deployment.
        podLabels["app.kubernetes.io/managed-by"] = "deployify";
        if (UsesWorkloadIdentity(svc))
        {
            podLabels["azure.workload.identity/use"] = "true";
        }

        return new PodTemplate
        {
            // Pod annotations belong under template.metadata, next to its labels.
            Metadata = new PodTemplateMeta { Labels = podLabels, Annotations = PodAnnotations(svc, job) },
            Spec = new PodSpec
            {
                ServiceAccountName = svc.NeedsServiceAccount ? svc.ServiceName : null,
                RestartPolicy = restartPolicy,
                ImagePullSecrets = NullIfEmpty([.. svc.ImagePullSecrets.Select(n => new PullSecretReference { Name = n })]),
                Containers = [Container(svc)],
                Volumes = NullIfEmpty(PodVolumes(svc)),
                SecurityContext = svc.RestrictedPodSecurity
                    ? new PodSecurityContext
                    {
                        RunAsNonRoot = true,
                        SeccompProfile = new SeccompProfile { Type = "RuntimeDefault" },
                        // A safe sysctl: Kubernetes and OpenShift allow it in restricted pods.
                        Sysctls = svc.UnprivilegedPortStart is { } port
                            ? [new Sysctl { Name = UnprivilegedPortStartSysctl, Value = port.ToString(CultureInfo.InvariantCulture) }]
                            : null
                    }
                    : null
            }
        };
    }

    /// <summary>The volume of the certificate OpenShift's service CA issues the Service (reencrypt Routes).</summary>
    private const string ServingCertificateVolume = "serving-cert";

    /// <summary>The pod's volumes: the serving certificate, the Key Vault CSI mount, then one per claim.</summary>
    private static List<Volume> PodVolumes(KubernetesServiceManifest svc)
    {
        var volumes = new List<Volume>();
        if (svc.UsesServingCertificate)
        {
            volumes.Add(new Volume
            {
                Name = ServingCertificateVolume,
                Secret = new SecretVolumeSource { SecretName = KubernetesManifestGenerator.ServingCertificateSecretName(svc) }
            });
        }

        if (svc.UsesKeyVaultCsi)
        {
            volumes.Add(new Volume
            {
                Name = "keyvault-secrets",
                Csi = new CsiVolumeSource
                {
                    Driver = "secrets-store.csi.k8s.io",
                    ReadOnly = true,
                    VolumeAttributes = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["secretProviderClass"] = KubernetesManifestGenerator.SecretProviderClassName(svc)
                    }
                }
            });
        }

        volumes.AddRange(svc.Volumes.Select(v => new Volume
        {
            Name = v.ClaimName,
            PersistentVolumeClaim = new PersistentVolumeClaimVolumeSource { ClaimName = v.ClaimName }
        }));
        return volumes;
    }

    /// <summary>Where the container sees each pod volume.</summary>
    private static List<VolumeMount> VolumeMounts(KubernetesServiceManifest svc)
    {
        var mounts = new List<VolumeMount>();
        if (svc.UsesServingCertificate)
        {
            mounts.Add(new VolumeMount
            {
                Name = ServingCertificateVolume, MountPath = KubernetesManifestGenerator.ServingCertificatePath, ReadOnly = true
            });
        }

        if (svc.UsesKeyVaultCsi)
        {
            // Mounting the volume is what makes the driver fetch the secrets and sync the
            // Secret the env vars read, so it's needed even though the app reads env vars.
            mounts.Add(new VolumeMount { Name = "keyvault-secrets", MountPath = KubernetesManifestGenerator.KeyVaultMountPath, ReadOnly = true });
        }

        mounts.AddRange(svc.Volumes.Select(v => new VolumeMount
        {
            Name = v.ClaimName, MountPath = v.MountPath, ReadOnly = v.ReadOnly ? true : null
        }));
        return mounts;
    }

    private static Container Container(KubernetesServiceManifest svc)
    {
        var envFrom = new List<EnvFromSource>();
        if (svc.HasConfigMap)
        {
            envFrom.Add(new EnvFromSource { ConfigMapRef = new LocalObjectReference { Name = $"{svc.ServiceName}-config" } });
        }

        if (svc.WritesSecretManifest)
        {
            envFrom.Add(new EnvFromSource { SecretRef = new LocalObjectReference { Name = KubernetesManifestGenerator.SecretName(svc) } });
        }

        var env = new List<KubernetesEnvVar>();
        if (svc.UsesSecretRefs)
        {
            env.AddRange(KubernetesSecretEnv.Render(KubernetesManifestGenerator.SecretName(svc), svc.SecretEnv, svc.Env.Keys));
        }

        if (svc.UsesVaultAgent)
        {
            // Lets the app find the file: builder.Configuration.AddJsonFile(
            //   Environment.GetEnvironmentVariable("DEPLOYIFY_SECRETS_FILE")!, optional: true, reloadOnChange: true)
            env.Add(new KubernetesEnvVar(KubernetesManifestGenerator.SecretsFileVariable,
                KubernetesManifestGenerator.VaultSecretsFilePath(svc)));
        }

        // Probes: TCP by default; HTTP only on an HTTP port when explicitly configured. Liveness
        // gets its own path or stays TCP: the readiness path usually checks dependencies, and a
        // failing liveness probe restarts the pod (see KubernetesTargetConfig.HealthCheckLivenessPath).
        // A probe of the AppHost replaces the one of its type.
        var probePort = svc.Ports.FirstOrDefault(p => p.IsHttp) ?? svc.Ports.FirstOrDefault();
        Probe? Probe(string type, int delay, int period, string? path)
        {
            if (AppHostProbe(svc, type) is { } own)
            {
                return own;
            }

            if (probePort is null || svc.HealthCheckType == HealthCheckTypes.None)
            {
                return null;
            }

            var useHttp = svc.HealthCheckType == HealthCheckTypes.Http && probePort.IsHttp && path is not null;
            return new Probe
            {
                HttpGet = useHttp ? new HttpGetAction { Path = path!, Port = probePort.Name } : null,
                TcpSocket = useHttp ? null : new TcpSocketAction { Port = probePort.Name },
                InitialDelaySeconds = delay,
                PeriodSeconds = period
            };
        }

        return new Container
        {
            Name = svc.ServiceName,
            Image = ImageReference.Format(svc.Image!, svc.ImageTag),
            Command = svc.Command is null ? null : [.. svc.Command.Select(c => new Quoted(c))],
            Args = svc.Args is null ? null : [.. svc.Args.Select(a => new Quoted(a))],
            Ports = NullIfEmpty([.. svc.Ports.Select(p => new NamedContainerPort { Name = p.Name, ContainerPort = p.ContainerPort, Protocol = p.Protocol })]),
            EnvFrom = NullIfEmpty(envFrom),
            Env = NullIfEmpty(
            [
                .. env.Select(e => e.IsSecretRef
                    ? new EnvVar
                    {
                        Name = e.Name,
                        ValueFrom = new EnvVarSource { SecretKeyRef = new SecretKeySelector { Name = e.SecretName!, Key = e.SecretKey! } }
                    }
                    : new EnvVar { Name = e.Name, Value = e.Value ?? "" })
            ]),
            Resources = Resources(svc),
            StartupProbe = AppHostProbe(svc, ResourceProbe.Startup),
            LivenessProbe = Probe(ResourceProbe.Liveness, 15, 20, svc.HealthCheckLivenessPath),
            ReadinessProbe = Probe(ResourceProbe.Readiness, 5, 10, svc.HealthCheckPath),
            VolumeMounts = NullIfEmpty(VolumeMounts(svc)),
            // No runAsUser: OpenShift assigns each namespace its own UID range and rejects any other.
            SecurityContext = svc.RestrictedPodSecurity
                ? new ContainerSecurityContext { AllowPrivilegeEscalation = false, Capabilities = new Capabilities { Drop = ["ALL"] } }
                : null
        };
    }

    /// <summary>The container's CPU and memory; what is empty is left out.</summary>
    internal static ResourceRequirements Resources(KubernetesServiceManifest svc)
    {
        static ResourceList? List(string cpu, string memory)
            => cpu.Length == 0 && memory.Length == 0 ? null : new ResourceList { Cpu = OrNull(cpu), Memory = OrNull(memory) };
        static string? OrNull(string text) => text.Length == 0 ? null : text;

        return new ResourceRequirements { Requests = List(svc.CpuRequest, svc.MemoryRequest), Limits = List(svc.CpuLimit, svc.MemoryLimit) };
    }

    /// <summary>The probe the AppHost gives the service (<c>WithHttpProbe</c>), or null: it has none, or probes are off.</summary>
    private static Probe? AppHostProbe(KubernetesServiceManifest svc, string type)
    {
        if (svc.HealthCheckType == HealthCheckTypes.None || svc.Probes.FirstOrDefault(p => p.Settings.Type == type) is not { } probe)
        {
            return null;
        }

        // Below the minimum means "not set": Kubernetes would turn a period of 0 down.
        static int? AtLeast(int min, int? value) => value >= min ? value : null;
        return new Probe
        {
            HttpGet = new HttpGetAction { Path = probe.Path, Port = probe.Port, Scheme = probe.Https ? "HTTPS" : null },
            InitialDelaySeconds = AtLeast(0, probe.Settings.InitialDelaySeconds),
            PeriodSeconds = AtLeast(1, probe.Settings.PeriodSeconds),
            TimeoutSeconds = AtLeast(1, probe.Settings.TimeoutSeconds),
            FailureThreshold = AtLeast(1, probe.Settings.FailureThreshold),
            SuccessThreshold = AtLeast(1, probe.Settings.SuccessThreshold)
        };
    }

    private static ServiceManifest Service(KubernetesServiceManifest svc) => new()
    {
        // reencrypt: OpenShift's service CA issues the Service a certificate into this Secret.
        Metadata = Meta(svc, annotations: svc.UsesServingCertificate
            ? new Dictionary<string, Quoted>(StringComparer.Ordinal)
            {
                [KubernetesManifestGenerator.ServingCertificateAnnotation] = new(KubernetesManifestGenerator.ServingCertificateSecretName(svc))
            }
            : null),
        Spec = new ServiceSpec
        {
            Selector = new Dictionary<string, string>(StringComparer.Ordinal) { ["app"] = svc.ServiceName },
            Ports = [.. svc.Ports.Select(p => new ServicePort { Name = p.Name, Port = p.ContainerPort, TargetPort = p.Name, Protocol = p.Protocol })]
        }
    };

    /// <summary>
    /// The port the Ingress or Route sends requests to: an external HTTP binding first, and of those
    /// the plain-HTTP one, since a project's https binding has nothing listening without a certificate
    /// and the Ingress terminates TLS itself.
    /// </summary>
    internal static KubernetesPort PublicHttpPort(KubernetesServiceManifest svc)
        => svc.Ports.Where(p => p.IsHttp)
            .OrderByDescending(p => p.IsExternal)
            .ThenBy(p => string.Equals(p.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .First();

    /// <summary>What the files of a service's HTTPRoutes start with: <c>httproute.yaml</c>, <c>httproute-2.yaml</c>, …</summary>
    private const string HttpRouteFilePrefix = "httproute";

    /// <summary>The names of the service's HTTPRoutes; none without a Gateway.</summary>
    internal static IEnumerable<string> HttpRouteNames(KubernetesServiceManifest svc) => HttpRoutes(svc).Select(r => r.Name);

    /// <summary>
    /// A route for each path, since all of an HTTPRoute's hostnames share its rules: the first is named after the service,
    /// any other <c>{service}.2</c> and on, which no service can be named.
    /// </summary>
    private static IEnumerable<(string Name, IReadOnlyList<KubernetesHost> Hosts)> HttpRoutes(KubernetesServiceManifest svc)
        => svc.Gateway is null ? [] : svc.Hosts.GroupBy(h => h.Path, StringComparer.Ordinal).Select((hosts, i) =>
            (i == 0 ? svc.ServiceName : $"{svc.ServiceName}.{(i + 1).ToString(CultureInfo.InvariantCulture)}", (IReadOnlyList<KubernetesHost>)[.. hosts]));

    /// <summary>The annotation that says an HTTPRoute's addresses are plain HTTP; the route itself doesn't.</summary>
    internal const string SchemeAnnotation = "deployify/scheme";

    private static HttpRouteManifest HttpRoute(KubernetesServiceManifest svc, string name, IReadOnlyList<KubernetesHost> hosts) => new()
    {
        Metadata = Meta(svc, name, svc.Gateway!.Https ? null : new Dictionary<string, Quoted>(StringComparer.Ordinal) { [SchemeAnnotation] = "http" }),
        Spec = new HttpRouteSpec
        {
            ParentRefs =
            [
                new HttpRouteParent
                {
                    Name = svc.Gateway.Name.Trim(),
                    Namespace = string.IsNullOrWhiteSpace(svc.Gateway.Namespace) ? null : new Quoted(svc.Gateway.Namespace.Trim()),
                    SectionName = string.IsNullOrWhiteSpace(svc.Gateway.SectionName) ? null : new Quoted(svc.Gateway.SectionName.Trim())
                }
            ],
            Hostnames = [.. hosts.Select(h => new Quoted(h.Host))],
            Rules =
            [
                new HttpRouteRule
                {
                    Matches = [new HttpRouteMatch { Path = new HttpRoutePath { Value = hosts[0].Path } }],
                    BackendRefs = [new HttpRouteBackend { Name = svc.ServiceName, Port = PublicHttpPort(svc).ContainerPort }]
                }
            ]
        }
    };

    /// <summary>
    /// Each host's paths to the service, unchanged: no rewrite, which on ingress-nginx sent every
    /// request to <c>/</c>. With TLS, the hosts' certificate is in <see cref="KubernetesServiceManifest.IngressTlsSecretName"/>.
    /// </summary>
    private static IngressManifest Ingress(KubernetesServiceManifest svc)
    {
        var httpPort = PublicHttpPort(svc);
        return new IngressManifest
        {
            HasGeneratedHost = svc.IngressHost is not null,
            Metadata = Meta(svc, annotations: svc.IngressAnnotations.Count == 0
                ? null
                : svc.IngressAnnotations.ToDictionary(a => a.Key, a => new Quoted(a.Value), StringComparer.Ordinal)),
            Spec = new IngressSpec
            {
                IngressClassName = svc.IngressClassName,
                Tls = svc.IngressTlsSecretName is { } secret
                    ? [new IngressTls { Hosts = [.. svc.Hosts.Select(h => h.Host).Distinct(StringComparer.Ordinal)], SecretName = secret }]
                    : null,
                Rules =
                [
                    .. svc.Hosts.GroupBy(h => h.Host, StringComparer.Ordinal).Select(host => new IngressRule
                    {
                        Host = host.Key,
                        Http = new HttpIngressRuleValue
                        {
                            Paths =
                            [
                                .. host.Select(h => new HttpIngressPath
                                {
                                    Path = h.Path,
                                    PathType = "Prefix",
                                    Backend = new IngressBackend
                                    {
                                        Service = new IngressServiceBackend
                                        {
                                            Name = svc.ServiceName,
                                            Port = new ServiceBackendPort { Name = httpPort.Name }
                                        }
                                    }
                                })
                            ]
                        }
                    })
                ]
            }
        };
    }

    /// <summary>
    /// An OpenShift Route to the service's HTTP port. Without a host, OpenShift assigns
    /// <c>{service}-{namespace}.{apps domain}</c>; an apply leaves that assigned host alone.
    /// </summary>
    private static RouteManifest Route(KubernetesServiceManifest svc)
    {
        var httpPort = PublicHttpPort(svc);
        var termination = svc.RouteTermination.Trim().ToLowerInvariant();
        return new RouteManifest
        {
            Metadata = Meta(svc),
            Spec = new RouteSpec
            {
                Host = svc.RouteHost is null ? null : new Quoted(svc.RouteHost),
                Path = svc.Hosts.FirstOrDefault() is { Path: not "/" } host ? new Quoted(host.Path) : null,
                To = new RouteTargetReference { Name = svc.ServiceName },
                Port = new RoutePort { TargetPort = svc.RouteTargetPort ?? httpPort.Name },
                Tls = termination == "none"
                    ? null
                    : new RouteTls
                    {
                        Termination = termination,
                        InsecureEdgeTerminationPolicy = svc.RouteInsecurePolicy
                    }
            }
        };
    }

    /// <summary>
    /// A volume's PersistentVolumeClaim. <c>helm.sh/resource-policy: keep</c> makes <c>helm uninstall</c>
    /// leave it, so on the Helm target too only destroy's --volumes deletes data.
    /// </summary>
    private static PersistentVolumeClaimManifest Claim(KubernetesServiceManifest svc, KubernetesVolume volume) => new()
    {
        Metadata = Meta(svc, volume.ClaimName, new Dictionary<string, Quoted>(StringComparer.Ordinal)
        {
            ["deployify/volume"] = volume.Name,
            ["helm.sh/resource-policy"] = "keep"
        }),
        Spec = new PersistentVolumeClaimSpec
        {
            AccessModes = ["ReadWriteOnce"],
            StorageClassName = volume.StorageClassName,
            Resources = new StorageRequest
            {
                Requests = new Dictionary<string, string>(StringComparer.Ordinal) { ["storage"] = volume.Size }
            }
        }
    };
}
