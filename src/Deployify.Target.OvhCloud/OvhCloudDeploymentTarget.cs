using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.OvhCloud;

/// <summary>
/// OVHcloud Managed Kubernetes Service. Services are deployed exactly as on the Kubernetes target
/// (same manifests, secrets, health-gated rollouts and destroy), with the cluster found through
/// the OVHcloud API: its status is checked before anything touches it, and its kubeconfig is
/// fetched from the API, so neither the Control Panel nor a hand-copied kubeconfig is needed.
/// Manifest settings come from targetConfig["kubernetes"], OVHcloud ones from targetConfig["ovhcloud"].
/// </summary>
public sealed class OvhCloudDeploymentTarget : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IServiceLogSource,
    IDisposable
{
    private readonly ILogger _logger;
    private readonly HttpMessageHandler? _apiHandler;

    /// <summary>
    /// Kubeconfigs already fetched in this process, by project, cluster and the file each was
    /// written to. Two environments on one cluster with different ovhcloud.kubeconfigPath values
    /// each get their own file, rather than the second being handed a path that was never written.
    /// </summary>
    private readonly HashSet<string> _connected = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    /// <summary>Kubeconfigs in Deployify's own folder that this target wrote, deleted when it's disposed.</summary>
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);

    /// <summary>Does the cluster work once it has been reached.</summary>
    internal KubernetesDeploymentTarget Kubernetes { get; }

    /// <summary>How often a cluster that is not ready yet is checked again.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromSeconds(15);

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Connections that failed in this process, by the same key as the kubeconfigs, with the reason.</summary>
    private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);

    public OvhCloudDeploymentTarget(IPublisher publisher, ILoggerFactory loggers)
        : this(publisher, loggers, ProcessRunner.Default, apiHandler: null)
    {
    }

    internal OvhCloudDeploymentTarget(
        IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes, HttpMessageHandler? apiHandler)
    {
        _logger = loggers.CreateLogger<OvhCloudDeploymentTarget>();
        _apiHandler = apiHandler;
        Kubernetes = new KubernetesDeploymentTarget(publisher, loggers.CreateLogger<KubernetesDeploymentTarget>())
        {
            Processes = processes
        };
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.OvhCloud;
    public string DisplayName => "OVHcloud Managed Kubernetes";

    // ── Configuration and connection ─────────────────────────────────────────

    internal static OvhCloudTargetConfig GetOvhConfig(EnvironmentConfig config)
        => config.TargetConfig.TryGetValue("ovhcloud", out var raw) && raw is JsonElement el
            ? el.Deserialize<OvhCloudTargetConfig>(TargetConfigJsonOptions.Default) ?? new OvhCloudTargetConfig()
            : raw as OvhCloudTargetConfig ?? new OvhCloudTargetConfig();

    internal static string? ProjectId(OvhCloudTargetConfig cfg) => Secrets.Resolve(cfg.ProjectId, "OVH_CLOUD_PROJECT_SERVICE");

    /// <summary>The folder of the kubeconfigs Deployify fetches: <c>{LocalApplicationData}/deployify/ovhcloud</c>.</summary>
    internal static string DefaultKubeconfigDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Path.GetTempPath();
        }

        return Path.Combine(root, "deployify", "ovhcloud");
    }

    /// <summary>
    /// Where a cluster's kubeconfig is kept unless ovhcloud.kubeconfigPath says otherwise:
    /// <c>{projectId}-{clusterId}-{fingerprint}-{process id}.kubeconfig</c>. It gives full admin
    /// access to the cluster, so every run writes a file of its own and deletes it when it ends
    /// (see <see cref="KubeconfigFiles"/>); the fingerprint of project and cluster lets the next run
    /// tell the files that a killed run left apart from anyone else's.
    /// </summary>
    internal static string DefaultKubeconfigPath(string projectId, string clusterId)
    {
        var fingerprint = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{projectId}/{clusterId}")), 0, 8);
        return Path.Combine(DefaultKubeconfigDirectory(),
            $"{Sanitize(projectId)}-{Sanitize(clusterId)}-{fingerprint}-{Environment.ProcessId}.kubeconfig");

        static string Sanitize(string s)
        {
            var chars = s.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }
    }

    private OvhApiClient Api(OvhCloudTargetConfig cfg)
        => new(cfg.Endpoint, OvhCredentials.From(cfg), _apiHandler, Time, cfg.TokenUrl);

    /// <summary>
    /// The environment as the Kubernetes target should see it: its kubeconfig is the one fetched
    /// from the OVHcloud API for ovhcloud.clusterId, once per process, after the cluster is READY.
    /// Without a project and cluster, kubernetes.kubeConfigPath (a kubeconfig downloaded from the
    /// Control Panel) is used as it is.
    /// </summary>
    internal async Task<EnvironmentConfig> ConnectAsync(EnvironmentConfig config, CancellationToken ct)
    {
        var ovh = GetOvhConfig(config);
        var kubernetes = KubernetesDeploymentTarget.GetConfig(config);
        var projectId = ProjectId(ovh);
        if (projectId is null || string.IsNullOrWhiteSpace(ovh.ClusterId))
        {
            if (kubernetes.KubeConfigPath is not null)
            {
                return config;
            }

            throw new InvalidOperationException(
                "The OVHcloud target needs targetConfig.ovhcloud.projectId (or OVH_CLOUD_PROJECT_SERVICE) and " +
                "targetConfig.ovhcloud.clusterId, or targetConfig.kubernetes.kubeConfigPath set to a kubeconfig " +
                "downloaded from the OVHcloud Control Panel.");
        }

        var path = ovh.KubeconfigPath is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : DefaultKubeconfigPath(projectId, ovh.ClusterId);
        if (ovh.KubeconfigPath is not { Length: > 0 })
        {
            lock (_owned)
            {
                if (_owned.Add(path))
                {
                    // Clear out the admin kubeconfigs that killed or crashed runs left, then make this
                    // run's file one that is deleted when the run ends.
                    KubeconfigFiles.SweepOnce(DefaultKubeconfigDirectory());
                    KubeconfigFiles.Acquire(path);
                }
            }
        }

        await _connectLock.WaitAsync(ct);
        try
        {
            var key = $"{projectId}/{ovh.ClusterId}|{path}";
            if (!_connected.Contains(key))
            {
                var info = await FetchKubeconfigAsync(config, ovh, projectId, key, path, ct);
                _logger.LogInformation("Connected to OVHcloud cluster {Name} ({Region}, Kubernetes {Version}).",
                    info.Name, info.Region, info.Version ?? "?");
                _connected.Add(key);
            }
        }
        finally
        {
            _connectLock.Release();
        }

        // An explicit kubeconfig would point at another cluster: the API's is the one for clusterId.
        // The context stays as configured; null uses the kubeconfig's current context.
        return WithKubeconfig(config, kubernetes, path);
    }

    private static EnvironmentConfig WithKubeconfig(EnvironmentConfig config, KubernetesTargetConfig kubernetes, string path)
    {
        kubernetes.KubeConfigPath = path;
        return config.WithTargetConfig("kubernetes",
            JsonSerializer.SerializeToElement(kubernetes, TargetConfigJsonOptions.Default));
    }

    /// <summary>
    /// Waits for the cluster and writes its kubeconfig to <paramref name="path"/>. A cluster that is
    /// being updated in place (UPDATING, REDEPLOYING) is used as soon as its API server answers,
    /// with a warning, rather than waited for: OVHcloud applies patch updates by itself, and its
    /// API server keeps working through a rolling node update. A failure is remembered for the
    /// rest of the run, so later steps report it at once instead of waiting all over again.
    /// </summary>
    private async Task<OvhKubeCluster> FetchKubeconfigAsync(
        EnvironmentConfig config, OvhCloudTargetConfig ovh, string projectId, string key, string path, CancellationToken ct)
    {
        if (_failed.TryGetValue(key, out var earlier))
        {
            throw new InvalidOperationException(earlier);
        }

        try
        {
            using var api = Api(ovh);
            var cluster = new OvhKubernetesCluster(api, projectId, ovh.ClusterId!);
            var written = false;
            var info = await cluster.WaitUntilReadyAsync(
                ovh.WaitForReady, TimeSpan.FromSeconds(Math.Max(0, ovh.ReadyTimeoutSeconds)), ReadyPollInterval,
                _logger, Time, ct,
                usableWhileChanging: async (_, token) =>
                {
                    if (!written)
                    {
                        await cluster.WriteKubeconfigAsync(path, token);
                        written = true;
                    }

                    return await AnswersAsync(WithKubeconfig(config, KubernetesDeploymentTarget.GetConfig(config), path), token);
                });
            if (!written)
            {
                await cluster.WriteKubeconfigAsync(path, ct);
            }

            if (!info.IsReady)
            {
                _logger.LogWarning(
                    "OVHcloud cluster {Name} is {Status}, but its API server answers, so Deployify goes ahead. " +
                    "Pods may move while OVHcloud updates the nodes.", info.Name, info.Status);
            }

            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _failed[key] = ex.Message;
            throw;
        }
    }

    /// <summary>True when the cluster's API server answers through the given kubeconfig.</summary>
    private async Task<bool> AnswersAsync(EnvironmentConfig connected, CancellationToken ct)
    {
        try
        {
            return (await Kubernetes.PingAsync(connected, ct)).Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends => Kubernetes.SupportedSecretBackends;

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
    {
        // Only the Kubernetes Secret store talks to the cluster; it connects when it's first used,
        // with the caller's cancellation token.
        return config.Secrets.Backend == SecretBackendType.KubernetesSecret
            ? new OvhCloudSecretStore(this, config, storeLogger)
            : Kubernetes.CreateSecretStore(config, storeLogger);
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary>The Kubernetes target's logs, once the cluster's kubeconfig is fetched.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var connected = await ConnectAsync(config, ct);
        await foreach (var line in Kubernetes.ReadLogsAsync(connected, query, ct))
        {
            yield return line;
        }
    }

    // ── IDeploymentTarget ─────────────────────────────────────────────────────

    /// <summary>Checks the cluster's status through the OVHcloud API, then the Kubernetes API itself.</summary>
    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var ovh = GetOvhConfig(config);
        try
        {
            if (ProjectId(ovh) is { } projectId && !string.IsNullOrWhiteSpace(ovh.ClusterId))
            {
                using var api = Api(ovh);
                var cluster = await new OvhKubernetesCluster(api, projectId, ovh.ClusterId).GetAsync(ct);
                if (!cluster.IsReady && !cluster.IsInService)
                {
                    return (false, $"OVHcloud cluster '{cluster.Name}' ({cluster.Region}) is {cluster.Status}, not READY.");
                }
            }

            return await Kubernetes.PingAsync(await ConnectAsync(config, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    // Generating manifests and describing them needs no cluster, and so no OVHcloud credentials.

    public Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => Kubernetes.GenerateAsync(manifest, config, outputDirectory, ct);

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => Kubernetes.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var explanations = await Kubernetes.ExplainAsync(manifest, config, ct);
        var ovh = GetOvhConfig(config);
        if (!string.IsNullOrWhiteSpace(ovh.ClusterId))
        {
            foreach (var explanation in explanations)
            {
                explanation.AdditionalInfo["ovhcloud cluster"] = ovh.ClusterId;
            }
        }

        return explanations;
    }

    public Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.GetDependenciesAsync(manifest, config, ct);

    // Validate, plan, diff and apply report an unreachable cluster the way the Kubernetes target
    // does (a warning, services that could not be checked, failed services) instead of throwing:
    // the commands print those, and still write the artifacts.

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        // A setup that can never deploy is an error here, not a cluster that happens to be away.
        var mistake = ConfigurationError(config);
        EnvironmentConfig? connected = null;
        string? error = null;
        if (mistake is null)
        {
            try
            {
                connected = await ConnectAsync(config, ct);
            }
            catch (OvhApiException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                mistake = ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
            }
        }

        if (connected is not null)
        {
            return await Kubernetes.ValidateAsync(manifest, connected, outputDirectory, ct);
        }

        var files = await Kubernetes.GenerateAsync(manifest, config, outputDirectory, ct);
        if (mistake is not null)
        {
            return [new ValidationResult { ArtifactName = "targetConfig.ovhcloud", Errors = [mistake] },
                .. files.Select(f => new ValidationResult { ArtifactName = f, Errors = [] })];
        }

        _logger.LogWarning("Skipping server-side validation: {Error}", error);
        return [.. files.Select(f => new ValidationResult { ArtifactName = f, Errors = [] })];
    }

    /// <summary>
    /// What is wrong with the OVHcloud settings themselves, found without calling the API: no
    /// project and cluster (and no kubeconfig instead), no complete credentials, an unknown
    /// endpoint. Null when they can be used.
    /// </summary>
    internal string? ConfigurationError(EnvironmentConfig config)
    {
        var ovh = GetOvhConfig(config);
        if (ProjectId(ovh) is null || string.IsNullOrWhiteSpace(ovh.ClusterId))
        {
            return KubernetesDeploymentTarget.GetConfig(config).KubeConfigPath is not null
                ? null
                : "The OVHcloud target needs targetConfig.ovhcloud.projectId (or OVH_CLOUD_PROJECT_SERVICE) and " +
                  "targetConfig.ovhcloud.clusterId, or targetConfig.kubernetes.kubeConfigPath set to a kubeconfig " +
                  "downloaded from the OVHcloud Control Panel.";
        }

        try
        {
            // Checks the credentials and the endpoint, and sends nothing.
            using var api = Api(ovh);
            return null;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => PlanResult.FromDiff(await DiffAsync(manifest, config, outputDirectory, ct));

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (connected, error) = await TryConnectAsync(config, ct);
        if (connected is not null)
        {
            return await Kubernetes.DiffAsync(manifest, connected, outputDirectory, ct);
        }

        await Kubernetes.GenerateAsync(manifest, config, outputDirectory, ct);
        return
        [
            .. (await Kubernetes.ExplainAsync(manifest, config, ct)).Select(s => new DiffEntry
            {
                ServiceName = s.Name, Kind = DiffKind.Unknown, Reason = error
            })
        ];
    }

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (connected, error) = await TryConnectAsync(config, ct);
        if (connected is not null)
        {
            return await Kubernetes.ApplyAsync(manifest, connected, outputDirectory, ct);
        }

        return
        [
            .. (await Kubernetes.ExplainAsync(manifest, config, ct)).Select(s => new DeploymentResult
            {
                ServiceName = s.Name, Success = false, Error = error
            })
        ];
    }

    private async Task<(EnvironmentConfig? Config, string? Error)> TryConnectAsync(EnvironmentConfig config, CancellationToken ct)
    {
        try
        {
            return (await ConnectAsync(config, ct), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex.Message);
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
        => await Kubernetes.CaptureAsync(manifest, await ConnectAsync(config, ct), service, ct);

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
        => await Kubernetes.ApplyServiceAsync(manifest, await ConnectAsync(config, ct), outputDirectory, service, ct);

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
        => await Kubernetes.ObserveAsync(await ConnectAsync(config, ct), service, revision, ct);

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
        => await Kubernetes.RestoreAsync(await ConnectAsync(config, ct), snapshot, ct);

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.HasNativeRollbackAsync(config, ct);

    /// <summary>
    /// Also unavailable when the cluster can't be reached: the plain apply then reports that per
    /// service, rather than the rollout failing on its first snapshot.
    /// </summary>
    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        if (await Kubernetes.GetUnavailableReasonAsync(config, ct) is { } reason)
        {
            return reason;
        }

        var (_, error) = await TryConnectAsync(config, ct);
        return error;
    }

    public async Task CompleteAsync(AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await ((IRolloutTarget)Kubernetes).CompleteAsync(manifest, await ConnectAsync(config, ct), outputDirectory, ct);

    // ── Canary and blue-green: the Kubernetes target's, on the connected cluster ──

    public RolloutStrategyMode StrategyMode => Kubernetes.StrategyMode;

    public TrafficPrecision Precision => Kubernetes.Precision;

    public Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
        => Kubernetes.GetStrategyUnsupportedReasonAsync(manifest, config, service, strategy, ct);

    public async Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
        => await Kubernetes.StartCandidateAsync(manifest, await ConnectAsync(config, ct), outputDirectory, service, strategy, before, ct);

    public async Task<HealthObservation> ObserveCandidateAsync(
        EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => await Kubernetes.ObserveCandidateAsync(await ConnectAsync(config, ct), service, candidate, ct);

    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
        => await Kubernetes.ShiftTrafficAsync(await ConnectAsync(config, ct), service, candidate, percent, ct);

    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
        => await Kubernetes.PromoteAsync(manifest, await ConnectAsync(config, ct), outputDirectory, service, candidate, ct);

    public async Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => await Kubernetes.FinishAsync(await ConnectAsync(config, ct), service, candidate, ct);

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
        => await Kubernetes.ListManagedAsync(await ConnectAsync(config, ct), ct);

    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
        => await Kubernetes.DeleteServiceAsync(await ConnectAsync(config, ct), service, options, ct);

    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(
        EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => await ((IResourceLifecycle)Kubernetes).DestroyEnvironmentAsync(await ConnectAsync(config, ct), options, ct);

    /// <summary>What the Kubernetes target keeps, plus the cluster itself, which Deployify never touches.</summary>
    public async Task<IReadOnlyList<string>> DescribeKeptAsync(
        EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var kept = new List<string>(await Kubernetes.DescribeKeptAsync(config, options, ct));
        var ovh = GetOvhConfig(config);
        kept.Add(string.IsNullOrWhiteSpace(ovh.ClusterId)
            ? "the OVHcloud cluster and its node pools"
            : $"the OVHcloud cluster {ovh.ClusterId} and its node pools");
        return kept;
    }

    // ── Cleanup ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Deletes the kubeconfigs this target wrote to Deployify's own folder, which give full admin
    /// access to the cluster. The CLI doesn't dispose its targets, so they are deleted when the process
    /// exits too; aspire deploy disposes them when it is done. A target used again afterwards
    /// fetches its kubeconfigs again.
    /// </summary>
    public void Dispose()
    {
        _connectLock.Wait();
        try
        {
            lock (_owned)
            {
                foreach (var path in _owned)
                {
                    KubeconfigFiles.Release(path);
                }

                _owned.Clear();
            }

            _connected.Clear();
        }
        finally
        {
            _connectLock.Release();
        }
    }
}
