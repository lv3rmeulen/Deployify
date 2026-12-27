using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Core.SecretBackends;
using Deployify.Core.ServiceLogs;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.OpenShift;

/// <summary>
/// Red Hat OpenShift (OCP, OKD, ROSA, ARO, OpenShift Dedicated). Services are deployed as on the
/// Kubernetes target (same namespaces, ConfigMaps, secrets, health-gated rollouts, canary and
/// blue-green, destroy), with what OpenShift adds or requires:
/// <list type="bullet">
/// <item>External HTTP bindings get a Route (TLS at the router by default) instead of an Ingress;
/// without a base domain OpenShift picks the host.</item>
/// <item>Pods carry the restricted security context, with no fixed user ID, so the default
/// restricted-v2 SCC admits them.</item>
/// <item>Deployify can log in with a token (<c>openshift.server</c> and OPENSHIFT_TOKEN) instead of
/// relying on <c>oc login</c>, and checks the cluster really serves Routes before deploying any.</item>
/// </list>
/// Manifest settings come from targetConfig["kubernetes"], OpenShift ones from targetConfig["openshift"].
/// </summary>
public sealed class OpenShiftDeploymentTarget
    : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle,
        IResourceSourceProvider, IServiceLogSource, IJobTarget, IDisposable
{
    /// <summary>API server URL used when openshift.server is unset.</summary>
    public const string ServerVariable = "OPENSHIFT_SERVER";

    /// <summary>Token used when openshift.token is unset.</summary>
    public const string TokenVariable = "OPENSHIFT_TOKEN";

    /// <summary>The API group only OpenShift serves, checked before Routes are deployed.</summary>
    internal const string RouteApi = "route.openshift.io/v1";

    private readonly ILogger _logger;

    /// <summary>Kubeconfig files already written in this process, with the fingerprint of what each holds.</summary>
    private readonly Dictionary<string, string> _written =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Kubeconfigs of Deployify's own (no openshift.kubeconfigPath) this target wrote, deleted on dispose.</summary>
    private readonly List<string> _owned = [];

    /// <summary>Clusters (kubeconfig and context) already found to serve Routes in this process.</summary>
    private readonly HashSet<string> _checked = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _connectLock = new(1, 1);

    /// <summary>Warnings about the login settings already given in this process.</summary>
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    /// <summary>Does the cluster work.</summary>
    internal KubernetesDeploymentTarget Kubernetes { get; }

    private IProcessRunner Processes { get; }

    /// <summary>The Kubernetes API client used without kubectl; tests replace it.</summary>
    internal Func<KubernetesTargetConfig, CancellationToken, Task<KubernetesApiClient>> ApiClients { get; init; }

    public OpenShiftDeploymentTarget(IPublisher publisher, ILoggerFactory loggers)
        : this(publisher, loggers, ProcessRunner.Default)
    {
    }

    internal OpenShiftDeploymentTarget(IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes)
    {
        _logger = loggers.CreateLogger<OpenShiftDeploymentTarget>();
        Processes = processes;
        ApiClients = (kubernetes, ct) => KubernetesApiClient.CreateAsync(kubernetes, _logger, ct);
        Kubernetes = new KubernetesDeploymentTarget(publisher, loggers.CreateLogger<KubernetesDeploymentTarget>())
        {
            Processes = processes
        };
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.OpenShift;
    public string DisplayName => "OpenShift";

    // ── Configuration and connection ─────────────────────────────────────────

    internal static OpenShiftTargetConfig GetOpenShiftConfig(EnvironmentConfig config)
        => config.TargetConfig.TryGetValue("openshift", out var raw) && raw is JsonElement el
            ? el.Deserialize<OpenShiftTargetConfig>(TargetConfigJsonOptions.Default) ?? new OpenShiftTargetConfig()
            : raw as OpenShiftTargetConfig ?? new OpenShiftTargetConfig();

    /// <summary>
    /// The kubernetes section with Routes and restricted pods as the environment asks. Both can be set
    /// under openshift or, as on the Kubernetes target, under kubernetes (an environment moved over
    /// from it keeps its settings): one set in only one place is used, and one set in both places
    /// must agree, rather than one quietly winning. Neither: both on.
    /// </summary>
    /// <remarks>
    /// The result keeps both settings, even when off, so preparing a prepared environment again
    /// (<see cref="Prepare"/>, <see cref="ConnectAsync"/>) gives the same answer.
    /// </remarks>
    private static KubernetesTargetConfig KubernetesConfig(EnvironmentConfig config, OpenShiftTargetConfig openshift)
    {
        var kubernetes = KubernetesDeploymentTarget.GetConfig(config);

        if (SetInOpenShift(config, "routes"))
        {
            if (kubernetes.Routes is not null && !SameJson(kubernetes.Routes, openshift.Routes))
            {
                throw Conflict("routes");
            }

            kubernetes.Routes = openshift.Routes;
        }
        else
        {
            kubernetes.Routes ??= openshift.Routes;
        }

        if (SetInOpenShift(config, "restrictedPodSecurity"))
        {
            if (kubernetes.RestrictedPodSecurity is { } own && own != openshift.RestrictedPodSecurity)
            {
                throw Conflict("restrictedPodSecurity");
            }

            kubernetes.RestrictedPodSecurity = openshift.RestrictedPodSecurity;
        }
        else
        {
            kubernetes.RestrictedPodSecurity ??= openshift.RestrictedPodSecurity;
        }

        return kubernetes;

        static InvalidOperationException Conflict(string setting) => new(
            $"targetConfig.kubernetes.{setting} and targetConfig.openshift.{setting} are both set, and differ. The " +
            $"OpenShift target reads one: keep it under openshift and remove targetConfig.kubernetes.{setting}.");
    }

    /// <summary>
    /// Whether the environment's openshift section sets <paramref name="setting"/> itself, rather than
    /// leaving it to its default. A section given as an object (not JSON) counts as setting everything.
    /// </summary>
    private static bool SetInOpenShift(EnvironmentConfig config, string setting)
        => config.TargetConfig.TryGetValue("openshift", out var raw) && raw switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } el => el.EnumerateObject()
                .Any(p => string.Equals(p.Name, setting, StringComparison.OrdinalIgnoreCase)),
            OpenShiftTargetConfig => true,
            _ => false
        };

    private static bool SameJson<T>(T a, T b)
        => JsonSerializer.Serialize(a, TargetConfigJsonOptions.Default) == JsonSerializer.Serialize(b, TargetConfigJsonOptions.Default);

    private static EnvironmentConfig With(EnvironmentConfig config, KubernetesTargetConfig kubernetes)
        => config.WithTargetConfig("kubernetes", JsonSerializer.SerializeToElement(kubernetes, TargetConfigJsonOptions.Default));

    /// <summary>
    /// The environment as the Kubernetes target should see it to render manifests: no cluster
    /// needed, so generate, explain and the dependency graph work without credentials.
    /// </summary>
    internal static EnvironmentConfig Prepare(EnvironmentConfig config)
        => With(config, KubernetesConfig(config, GetOpenShiftConfig(config)));

    /// <summary>
    /// The environment as the Kubernetes target should see it to talk to the cluster. With
    /// openshift.server (or OPENSHIFT_SERVER, see <see cref="ServerToLogInTo"/>), kubectl uses a
    /// kubeconfig Deployify writes for that server and the token; without, the configured kubeconfig
    /// and context, as <c>oc login</c> left them. With Routes on, the cluster must serve the Route
    /// API: a plain Kubernetes cluster would reject every route.yaml, so that is reported once, up front.
    /// </summary>
    internal async Task<EnvironmentConfig> ConnectAsync(EnvironmentConfig config, CancellationToken ct)
    {
        var openshift = GetOpenShiftConfig(config);
        var kubernetes = KubernetesConfig(config, openshift);

        await _connectLock.WaitAsync(ct);
        try
        {
            if (ServerToLogInTo(openshift, kubernetes) is { } server)
            {
                var token = Secrets.Resolve(openshift.Token, TokenVariable)
                            ?? throw new InvalidOperationException(
                                $"The OpenShift target logs in to {server} with a token: set {TokenVariable}, or " +
                                "targetConfig.openshift.token to an \"env:NAME\" reference. To use the kubeconfig " +
                                $"'oc login' wrote instead, leave openshift.server and {ServerVariable} unset.");
                var content = OpenShiftKubeconfig.Render(server, token, openshift.CertificateAuthority, openshift.InsecureSkipTlsVerify);
                var fingerprint = OpenShiftKubeconfig.Fingerprint(content);
                var own = openshift.KubeconfigPath is not { Length: > 0 };
                var path = own
                    ? OpenShiftKubeconfig.DefaultPath(server, content)
                    : Path.GetFullPath(openshift.KubeconfigPath!);
                if (!_written.TryGetValue(path, out var written))
                {
                    if (own)
                    {
                        // Clear out the kubeconfigs, and their tokens, that killed or crashed runs left.
                        OpenShiftKubeconfigFiles.SweepOnce(OpenShiftKubeconfig.DefaultDirectory());
                        OpenShiftKubeconfigFiles.Acquire(path);
                        _owned.Add(path);
                    }

                    await OpenShiftKubeconfig.WriteAsync(path, content, ct);
                    _written[path] = fingerprint;
                }
                else if (written != fingerprint)
                {
                    // Rewriting it would make kubectl run every later command of the other
                    // environment with this one's token (or TLS settings).
                    throw new InvalidOperationException(
                        $"Two environments log in to OpenShift with different tokens or TLS settings but share " +
                        $"openshift.kubeconfigPath '{path}', so one would run as the other. Give each environment " +
                        "its own kubeconfigPath, or leave it unset.");
                }

                // Another kubeconfig or context would point at another cluster.
                kubernetes.KubeConfigPath = path;
                kubernetes.Context = OpenShiftKubeconfig.ContextName;
            }

            if (kubernetes.Routes is { Enabled: true })
            {
                await EnsureRoutesAsync(kubernetes, ct);
            }
        }
        finally
        {
            _connectLock.Release();
        }

        return With(config, kubernetes);
    }

    /// <summary>
    /// The server to log in to with a token, or null to use the kubeconfig and context as configured.
    /// openshift.server, set in the environment, always wins. OPENSHIFT_SERVER only applies to an
    /// environment that names no kubeconfig or context of its own: one variable set for one
    /// environment (in a CI job, say) must not send another, configured for its own cluster, there.
    /// </summary>
    private string? ServerToLogInTo(OpenShiftTargetConfig openshift, KubernetesTargetConfig kubernetes)
    {
        var (server, warning) = LoginServer(openshift, kubernetes);
        if (warning is not null)
        {
            WarnOnce($"{server}|{openshift.Server}|{kubernetes.KubeConfigPath}|{kubernetes.Context}", warning);
        }

        return server;
    }

    /// <summary>
    /// <see cref="ServerToLogInTo"/> without the warning, for what only needs the answer: the server
    /// to log in to with a token, or null for the kubeconfig and context as configured, and what
    /// the environment's settings ignore, to warn about.
    /// </summary>
    internal static (string? Server, string? Warning) LoginServer(OpenShiftTargetConfig openshift, KubernetesTargetConfig kubernetes)
    {
        var ownKubeconfig = !string.IsNullOrWhiteSpace(kubernetes.Context) || !string.IsNullOrWhiteSpace(kubernetes.KubeConfigPath);
        if (!string.IsNullOrEmpty(openshift.Server))
        {
            var server = Secrets.Resolve(openshift.Server);
            return (server, server is not null && ownKubeconfig
                ? $"openshift.server is set, so Deployify logs in to {server} with a token and ignores " +
                  "kubernetes.kubeConfigPath and kubernetes.context. Remove one or the other."
                : null);
        }

        if (Environment.GetEnvironmentVariable(ServerVariable) is not { Length: > 0 } fromVariable)
        {
            return (null, null);
        }

        return ownKubeconfig
            ? (null, $"{ServerVariable} is set, but this environment names its own kubeconfig or context " +
                     $"(kubernetes.kubeConfigPath or kubernetes.context), so Deployify uses that and ignores {ServerVariable}. " +
                     $"To log in to {fromVariable} with a token instead, set targetConfig.openshift.server to \"env:{ServerVariable}\".")
            : (fromVariable, null);
    }

    /// <summary>Logs a warning once per process; ConnectAsync runs for every command a run sends.</summary>
    private void WarnOnce(string key, string warning)
    {
        if (_warned.Add(key))
        {
            _logger.LogWarning("{Warning}", warning);
        }
    }

    private async Task EnsureRoutesAsync(KubernetesTargetConfig kubernetes, CancellationToken ct)
    {
        var key = $"{kubernetes.KubeConfigPath}|{kubernetes.Context}";
        if (_checked.Contains(key))
        {
            return;
        }

        bool servesRoutes;
        try
        {
            if (await KubectlRunner.IsAvailableAsync(Processes, ct))
            {
                servesRoutes = await new KubectlRunner(kubernetes, _logger, Processes).ServesApiAsync(RouteApi, ct);
            }
            else
            {
                // Inside a pod without kubectl the Kubernetes target deploys through the API, so
                // ask the API. It refuses a kubeconfig or context, as the deploy itself would.
                using var api = await ApiClients(kubernetes, ct);
                servesRoutes = await api.ServesApiAsync(RouteApi, ct);
            }
        }
        catch (InvalidOperationException ex)
        {
            // Unreachable, or no kubectl outside a cluster: the Kubernetes target reports that
            // itself, per command.
            _logger.LogDebug("Could not check for the Route API: {Message}", ex.Message);
            return;
        }

        if (!servesRoutes)
        {
            throw new InvalidOperationException(
                $"The cluster doesn't serve the OpenShift Route API ({RouteApi}), so it isn't an OpenShift cluster. " +
                "Deploy to it with the kubernetes target, or set targetConfig.openshift.routes.enabled to false.");
        }

        _checked.Add(key);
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

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends => Kubernetes.SupportedSecretBackends;

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
    {
        // Only the Kubernetes Secret store talks to the cluster; it connects when it's first used.
        return config.Secrets.Backend == SecretBackendType.KubernetesSecret
            ? new OpenShiftSecretStore(this, config, storeLogger)
            : Kubernetes.CreateSecretStore(Prepare(config), storeLogger);
    }

    // ── Dashboard and logs ────────────────────────────────────────────────────

    /// <summary>
    /// The Kubernetes target's resource source, connected when it's first watched; Route hosts show up
    /// as the services' URLs.
    /// </summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
        => new OpenShiftResourceSource(this, config, options, loggers);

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

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        try
        {
            return await Kubernetes.PingAsync(await ConnectAsync(config, ct), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    public Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => Kubernetes.GenerateAsync(manifest, Prepare(config), outputDirectory, ct);

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => Kubernetes.PublishAsync(manifest, Prepare(config), appHostDirectory, ct);

    public Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.ExplainAsync(manifest, Prepare(config), ct);

    public Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.GetDependenciesAsync(manifest, Prepare(config), ct);

    // Validate, plan, diff and apply report a cluster they can't use as results (services that
    // could not be checked, failed services) instead of throwing, and still write the artifacts.

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (connected, error) = await TryConnectAsync(config, ct);
        if (connected is not null)
        {
            return await Kubernetes.ValidateAsync(manifest, connected, outputDirectory, ct);
        }

        // The artifacts are still written, but none of them was checked, and a login or cluster that
        // doesn't work fails the deploy just as surely: validate (and ci's validate step) fails with
        // why, rather than call every file valid.
        await GenerateAsync(manifest, config, outputDirectory, ct);
        return [new ValidationResult { ArtifactName = ClusterArtifact, Errors = [$"Couldn't validate against the cluster: {error}"] }];
    }

    /// <summary>What validate names the cluster when it can't be used, in place of a file.</summary>
    internal const string ClusterArtifact = "OpenShift cluster";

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

        await GenerateAsync(manifest, config, outputDirectory, ct);
        var entries = new List<DiffEntry>();
        foreach (var service in await ExplainAsync(manifest, config, ct))
        {
            entries.Add(new DiffEntry { ServiceName = service.Name, Kind = DiffKind.Unknown, Reason = error });
        }

        return entries;
    }

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var (connected, error) = await TryConnectAsync(config, ct);
        if (connected is not null)
        {
            return await Kubernetes.ApplyAsync(manifest, connected, outputDirectory, ct);
        }

        var results = new List<DeploymentResult>();
        foreach (var service in await ExplainAsync(manifest, config, ct))
        {
            results.Add(new DeploymentResult { ServiceName = service.Name, Success = false, Error = error });
        }

        return results;
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
        => await Kubernetes.CaptureAsync(manifest, await ConnectAsync(config, ct), service, ct);

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
        => await Kubernetes.ApplyServiceAsync(manifest, await ConnectAsync(config, ct), outputDirectory, service, ct);

    /// <summary>A Kubernetes Job in the job's project, under the same restricted pod security as its services.</summary>
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
        => await Kubernetes.RunJobAsync(new JobRunRequest
        {
            Manifest = request.Manifest,
            Config = await ConnectAsync(request.Config, ct),
            OutputDirectory = request.OutputDirectory,
            Job = request.Job,
            Timeout = request.Timeout,
            OnProgress = request.OnProgress
        }, ct);

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
        => await Kubernetes.ObserveAsync(await ConnectAsync(config, ct), service, revision, ct);

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
        => await Kubernetes.RestoreAsync(await ConnectAsync(config, ct), snapshot, ct);

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.HasNativeRollbackAsync(Prepare(config), ct);

    /// <summary>Also unavailable when the cluster can't be used, so the plain apply reports that per service.</summary>
    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        if (await Kubernetes.GetUnavailableReasonAsync(Prepare(config), ct) is { } reason)
        {
            return reason;
        }

        var (_, error) = await TryConnectAsync(config, ct);
        return error;
    }

    public async Task CompleteAsync(AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await ((IRolloutTarget)Kubernetes).CompleteAsync(manifest, await ConnectAsync(config, ct), outputDirectory, ct);

    // ── Canary and blue-green: the Kubernetes target's. The Route points at the service's
    // Service, so it follows the Service's selector switch and the canary's pod share. ──

    public RolloutStrategyMode StrategyMode => Kubernetes.StrategyMode;

    public TrafficPrecision Precision => Kubernetes.Precision;

    public Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
        => Kubernetes.GetStrategyUnsupportedReasonAsync(manifest, Prepare(config), service, strategy, ct);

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

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Kubernetes.DescribeKeptAsync(Prepare(config), options, ct);

    // ── Cleanup ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Deletes the kubeconfigs this target wrote, which hold the token. The CLI doesn't dispose its
    /// targets, so they are deleted when the process exits too; aspire deploy disposes them when it
    /// is done.
    /// </summary>
    public void Dispose()
    {
        _connectLock.Wait();
        try
        {
            foreach (var path in _owned)
            {
                OpenShiftKubeconfigFiles.Release(path);
                _written.Remove(path);
                _checked.RemoveWhere(key => key.StartsWith(path + "|", StringComparison.Ordinal));
            }

            _owned.Clear();
        }
        finally
        {
            _connectLock.Release();
        }
    }
}
