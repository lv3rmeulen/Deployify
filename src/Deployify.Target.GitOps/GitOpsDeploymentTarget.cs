using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.GitOps;

/// <summary>
/// Kubernetes, delivered through a GitOps controller. Deployify renders the Kubernetes target's
/// manifests into a folder per service in a config repository, commits and pushes them, and
/// registers each folder with the controller; the controller applies them to the cluster.
/// Everything except the controller's own objects and status is shared by Argo CD and Flux.
/// </summary>
public abstract partial class GitOpsDeploymentTarget
    : IDeploymentTarget, ISecretStoreProvider, IResourceLifecycle, IServiceLogSource, IRolloutStrategyTarget
{
    private readonly IPublisher _publisher;
    private readonly KubernetesManifestGenerator _generator;

    protected ILogger Logger { get; }

    protected IProcessRunner Processes { get; }

    /// <summary>
    /// The Kubernetes target does the parts that are the same with or without GitOps: secret
    /// backends, the out-of-band Secrets and explain.
    /// </summary>
    internal KubernetesDeploymentTarget Kubernetes { get; }

    /// <summary>How often <see cref="GitOpsTargetConfig.Wait"/> asks the controller; replaceable in tests.</summary>
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How much longer than the controller's own timeout <see cref="GitOpsTargetConfig.Wait"/> waits at least, so
    /// the controller's verdict (a failed health check) arrives before Deployify gives up; replaceable in tests.
    /// </summary>
    internal TimeSpan ControllerVerdictMargin { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long destroy waits for the controller to remove one service.</summary>
    private static readonly TimeSpan s_deleteTimeout = TimeSpan.FromMinutes(5);

    protected GitOpsDeploymentTarget(IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes)
    {
        _publisher = publisher;
        Logger = loggers.CreateLogger(GetType());
        _generator = new KubernetesManifestGenerator(Logger);
        Processes = processes;
        Kubernetes = new KubernetesDeploymentTarget(publisher, loggers.CreateLogger<KubernetesDeploymentTarget>())
        {
            Processes = processes
        };
    }

    /// <summary>
    /// The controller applies the Kubernetes target's manifests, so the pods are found the same
    /// way: kubectl, with the environment's kubeconfig and context.
    /// </summary>
    public IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(EnvironmentConfig config, ServiceLogQuery query, CancellationToken ct = default)
        => Kubernetes.ReadLogsAsync(config, query, ct);

    public abstract DeploymentTargetType TargetType { get; }

    public abstract string DisplayName { get; }

    // ── What differs per controller ───────────────────────────────────────────

    /// <summary>The controller's name in messages, e.g. "Argo CD".</summary>
    protected abstract string ControllerName { get; }

    /// <summary>A CRD that tells whether the controller is installed.</summary>
    protected abstract string ControllerCrd { get; }

    /// <summary>The kubectl resource of the per-service object (an Application, a Kustomization).</summary>
    protected abstract string RegistrationResource { get; }

    /// <summary>The per-service object's kind, for explain and messages.</summary>
    protected abstract string RegistrationKind { get; }

    /// <summary>Namespace the controller's objects live in.</summary>
    protected abstract string RegistrationNamespace(EnvironmentConfig config);

    /// <summary>The per-service object that points the controller at the service's folder.</summary>
    protected abstract string RenderServiceRegistration(KubernetesServiceManifest svc, EnvironmentConfig config, string repoPath);

    /// <summary>Objects shared by every service (a Flux GitRepository), or null when there are none.</summary>
    protected abstract string? RenderEnvironmentRegistration(EnvironmentConfig config);

    /// <summary>Reads the per-service object's status for <paramref name="commit"/>.</summary>
    protected abstract HealthObservation Evaluate(string? json, string commit);

    /// <summary>The commit the controller last took up for a service, from its object's status, or null.</summary>
    protected abstract string? ControllerRevision(string? json);

    /// <summary>True once the controller has applied <paramref name="commit"/>'s objects to the cluster, from its object's status.</summary>
    protected abstract bool HasApplied(string? json, string commit);

    /// <summary>Why the controller's progressive delivery can't run <paramref name="strategy"/> for <paramref name="svc"/>, or null.</summary>
    protected abstract string? StrategyUnsupportedReason(KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config);

    /// <summary>A service's files for a canary or blue-green strategy: the progressive-delivery controller's object added.</summary>
    protected abstract IReadOnlyList<(string FileName, string Content)> WithStrategy(
        KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config,
        IReadOnlyList<(string FileName, string Content)> files);

    // ── Canary and blue-green: committed for a controller in the cluster ──────

    /// <summary>Argo Rollouts or Flagger in the cluster moves the traffic; Deployify only commits their objects.</summary>
    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Native;

    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
    {
        var svc = (await GenerateServicesAsync(manifest, config, ct)).FirstOrDefault(s => s.ServiceName == service);
        return svc is null ? null : StrategyUnsupportedReason(svc, strategy, config);
    }

    /// <summary>
    /// What is wrong with the controller's settings that go into its objects and kubectl's
    /// arguments (its namespace, object names); empty when nothing is.
    /// </summary>
    protected virtual IEnumerable<string> SettingsProblems(EnvironmentConfig config) => [];

    /// <summary>Throws, listing every problem, when <see cref="SettingsProblems"/> finds any.</summary>
    private void CheckSettings(EnvironmentConfig config)
    {
        if (SettingsProblems(config).ToList() is { Count: > 0 } problems)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
    }

    /// <summary>
    /// Why the controller won't take up a pushed commit on its own, so nothing that waits for it
    /// (a rollout's health gate, <c>gitops.wait</c>) could finish; null when it will.
    /// </summary>
    protected virtual string? ControllerWontSyncReason(EnvironmentConfig config) => null;

    /// <summary>
    /// How long the controller waits for a service's objects to become ready before it reports them failed
    /// (Flux's <c>timeout</c>), or null when it reports that by itself, without a deadline of its own.
    /// </summary>
    protected virtual TimeSpan? ControllerTimeout(EnvironmentConfig config) => null;

    /// <summary>
    /// Why deleting this per-service object (its JSON as the cluster has it) would leave what it
    /// deployed running, or null when deleting it removes them. Destroy and prune count on that.
    /// </summary>
    protected virtual string? WhyDeletingLeavesItRunning(string registrationJson) => null;

    /// <summary>
    /// True when <see cref="WhyDeletingLeavesItRunning"/> has anything to check. Argo CD's
    /// Applications always carry the finalizer that deletes their resources.
    /// </summary>
    protected virtual bool DeletingMayLeaveItRunning => false;

    // ── Progressive delivery the registration's health doesn't cover (Flagger) ─

    /// <summary>What each commit changed for the progressive-delivery controller, by <c>service@commit</c>; in memory.</summary>
    private readonly ConcurrentDictionary<string, FlaggerExpectation> _expectations = new(StringComparer.Ordinal);

    /// <summary>
    /// Before a commit: whether the service has a progressive-delivery object whose outcome the
    /// registration's health doesn't include, and what it reports now (Flagger's lastAppliedSpec).
    /// </summary>
    private protected virtual Task<(bool Watch, string? Marker)> ProgressiveMarkerAsync(
        EnvironmentConfig config, string service, CancellationToken ct) => Task.FromResult((false, (string?)null));

    /// <summary>Once the registration is healthy at the commit: that object's verdict, or null when there is none.</summary>
    private protected virtual Task<HealthObservation?> ProgressiveStatusAsync(
        EnvironmentConfig config, string service, FlaggerExpectation? expected, CancellationToken ct)
        => Task.FromResult<HealthObservation?>(null);

    /// <summary>How long the progressive-delivery controller may take to notice a new version.</summary>
    private protected virtual TimeSpan ProgressiveGrace(EnvironmentConfig config, string service) => TimeSpan.Zero;

    private static string ExpectationKey(string service, string commit) => $"{service}@{commit}";

    /// <summary>Remembers, for the health checks of <paramref name="commit"/>, what it changed for the service.</summary>
    private void Expect(EnvironmentConfig config, string service, string commit, (bool Watch, string? Marker) marker, bool changed)
    {
        if (marker.Watch)
        {
            _expectations[ExpectationKey(service, commit)] = new FlaggerExpectation(marker.Marker, changed, ProgressiveGrace(config, service));
        }
    }

    /// <summary>A healthy registration counts only once the progressive-delivery controller agrees.</summary>
    private async Task<HealthObservation> WithProgressiveAsync(
        EnvironmentConfig config, string service, string commit, HealthObservation observed, CancellationToken ct)
        => observed.State == HealthState.Healthy &&
           await ProgressiveStatusAsync(config, service, _expectations.GetValueOrDefault(ExpectationKey(service, commit)), ct) is { } verdict
            ? verdict
            : observed;

    /// <summary>
    /// A registration still progressing at <paramref name="commit"/> counts as failed as soon as the
    /// service's new pods can't start (<see cref="NewPodsStatus"/>), rather than once the controller's
    /// deadline has passed, which is all the controller's own status says. Not for a canary or
    /// blue-green service: its pods belong to the progressive-delivery controller's workloads, which
    /// report their outcome themselves.
    /// </summary>
    private async Task<HealthObservation> WithNewPodsAsync(
        EnvironmentConfig config, string service, string? json, string commit, HealthObservation observed, CancellationToken ct)
    {
        if (observed.State != HealthState.Progressing || !HasApplied(json, commit) || RolloutStrategies.For(config, service).IsProgressive)
        {
            return observed;
        }

        try
        {
            var controller = Controller(config);
            var ns = KubernetesManifestGenerator.NamespaceFor(KubernetesConfig(config), service);
            if (await controller.GetJsonAsync("deployments.apps", ns, service, ct) is not { } deployment)
            {
                return observed;
            }

            var selector = $"app={service}";
            var problem = NewPodsStatus.Problem(deployment,
                await controller.ListJsonAsync("replicasets.apps", ns, selector, ct),
                await controller.ListJsonAsync("pods", ns, selector, ct));
            return problem is null ? observed : HealthObservation.Failed(problem);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only a shortcut: the controller's own verdict still comes.
            Logger.LogDebug("Could not read the pods of {Name} ({Message}).", service, ex.Message);
            return observed;
        }
    }

    /// <summary>Files whose change makes Flagger analyse the service again (its Secret is applied out of band).</summary>
    private static bool ChangesWorkload(IEnumerable<string> changedFiles)
        => changedFiles.Any(f => f is "deployment.yaml" or "configmap.yaml");

    /// <summary>Asks the controller to look at the repository now rather than at its next poll. Best effort.</summary>
    protected abstract Task RefreshAsync(
        ControllerClient client, EnvironmentConfig config, IReadOnlyList<string> registrationNames, CancellationToken ct);

    // ── Configuration and tools ───────────────────────────────────────────────

    internal static GitOpsTargetConfig GetGitOpsConfig(EnvironmentConfig config)
        => Read<GitOpsTargetConfig>(config, "gitops");

    internal static T Read<T>(EnvironmentConfig config, string key) where T : new()
        => config.TargetConfig.TryGetValue(key, out var raw) && raw is JsonElement el
            ? el.Deserialize<T>(TargetConfigJsonOptions.Default) ?? new T()
            : new T();

    internal static KubernetesTargetConfig KubernetesConfig(EnvironmentConfig config) => KubernetesDeploymentTarget.GetConfig(config);

    /// <summary>
    /// The environment's folder in the repository, with forward slashes and no leading or
    /// trailing slash. Throws for a path that would leave the repository.
    /// </summary>
    internal static string RepoPath(EnvironmentConfig config)
    {
        var raw = GetGitOpsConfig(config).Path;
        var path = (string.IsNullOrWhiteSpace(raw) ? $"deployify/{config.Name ?? "default"}" : raw)
            .Trim().Replace('\\', '/').Trim('/');
        var segments = path.Split('/');
        if (path.Length == 0 || path.Contains(':') || segments.Any(s => s is "" or "." or ".."))
        {
            throw new InvalidOperationException(
                $"targetConfig.gitops.path '{raw}' must be a relative folder in the repository, such as 'clusters/prod'.");
        }

        return path;
    }

    /// <summary>
    /// Deployify's clone: the configured folder, or one per environment and repository in the
    /// user's own application data (<c>~/.local/share/deployify/gitops</c> on Linux,
    /// <c>%LOCALAPPDATA%\deployify\gitops</c> on Windows), as for the OpenShift and OVHcloud
    /// kubeconfigs. Not the temp folder, which every user of a Linux machine can write to: someone
    /// else could create the clone's folder first, with a git configuration of their own in it.
    /// </summary>
    internal static string CheckoutDirectory(EnvironmentConfig config)
    {
        var gitops = GetGitOpsConfig(config);
        if (!string.IsNullOrWhiteSpace(gitops.CheckoutDirectory))
        {
            return Path.GetFullPath(gitops.CheckoutDirectory);
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(gitops.RepoUrl)))[..8];
        var name = new string((config.Name ?? "default").Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        return Path.Combine(DefaultCheckoutRoot(), $"{name}-{hash}");
    }

    /// <summary>
    /// <c>{LocalApplicationData}/deployify/gitops</c>, created readable by its owner only; the temp
    /// folder only when there is no home directory (a container without one, say).
    /// </summary>
    internal static string DefaultCheckoutRoot()
    {
        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var root = Path.Combine(string.IsNullOrEmpty(data) ? Path.GetTempPath() : data, "deployify", "gitops");
        if (!Directory.Exists(root))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(root);
            }
            else
            {
                Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        return root;
    }

    private static string EnvironmentDirectory(GitRunner git, string repoPath)
        => Path.Combine(git.CheckoutDirectory, repoPath.Replace('/', Path.DirectorySeparatorChar));

    private static GitOpsTargetConfig RequireRepo(EnvironmentConfig config)
    {
        var gitops = GetGitOpsConfig(config);
        if (string.IsNullOrWhiteSpace(gitops.RepoUrl))
        {
            throw new InvalidOperationException("targetConfig.gitops.repoUrl is not set: the GitOps targets need a config repository.");
        }

        // Before anything is generated: the URL goes into the committed Application or GitRepository.
        GitRunner.CheckRepoUrl(gitops.RepoUrl);
        GitRunner.CheckBranch(gitops.Branch);
        return gitops;
    }

    /// <summary>The name of a service's Application or Kustomization: <see cref="KubernetesNames.RegistrationName"/>.</summary>
    protected static string RegistrationName(EnvironmentConfig config, string service)
        => KubernetesNames.RegistrationName(KubernetesConfig(config), service);

    /// <summary>The environment's name, as the owner file of its folder holds it.</summary>
    private static string EnvironmentName(EnvironmentConfig config) => config.Name ?? "default";

    /// <summary>Throws unless the environment folder in the synced clone is this environment's (<see cref="GitOpsTree.CheckOwner"/>).</summary>
    private static void CheckOwner(EnvironmentConfig config, string environment, string repoPath)
        => GitOpsTree.CheckOwner(environment, repoPath, EnvironmentName(config), service => RegistrationName(config, service));

    private GitRunner Git(EnvironmentConfig config) => new(CheckoutDirectory(config), Logger, Processes);

    private KubectlRunner Kubectl(EnvironmentConfig config) => new(KubernetesConfig(config), Logger, Processes);

    private protected ControllerClient Controller(EnvironmentConfig config) => new(KubernetesConfig(config), Logger, Processes);

    private Task<bool> GitAvailableAsync(CancellationToken ct) => GitRunner.IsAvailableAsync(Processes, ct);

    private Task<bool> KubectlAvailableAsync(CancellationToken ct) => KubectlRunner.IsAvailableAsync(Processes, ct);

    /// <summary>
    /// Why the tools apply needs aren't there, or null. kubectl is needed to register the
    /// services and to put secrets in the cluster; git always.
    /// </summary>
    private async Task<string?> MissingToolsAsync(EnvironmentConfig config, bool needKubectl, CancellationToken ct)
    {
        var missing = new List<string>();
        if (!await GitAvailableAsync(ct))
        {
            missing.Add("git");
        }

        if (needKubectl && !await KubectlAvailableAsync(ct))
        {
            missing.Add("kubectl");
        }

        return missing.Count == 0
            ? null
            : $"The {DisplayName} target needs {string.Join(" and ", missing)} on PATH.";
    }

    private static bool NeedsKubectl(EnvironmentConfig config, IReadOnlyList<KubernetesServiceManifest> services)
        => GetGitOpsConfig(config).Register || GetGitOpsConfig(config).Wait ||
           services.Any(s => (s.UsesSecretRefs && !s.UsesKeyVaultCsi) || s.RegistrySecret is not null);

    private async Task<IReadOnlyList<KubernetesServiceManifest>> GenerateServicesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct)
    {
        var cfg = KubernetesConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var problems = services.Select(s => KubernetesNames.RegistrationNameProblem(cfg, s.ServiceName)).OfType<string>().ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }

        return services;
    }

    private async Task<IReadOnlyList<string>> WriteTreeAsync(
        IReadOnlyList<KubernetesServiceManifest> services, EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        RequireRepo(config);
        CheckSettings(config);
        var repoPath = RepoPath(config);
        return await GitOpsTree.WriteAsync(
            services, svc => RenderServiceRegistration(svc, config, repoPath), RenderEnvironmentRegistration(config),
            GitOpsTree.TreeDirectory(outputDirectory), ct, Adjust(config));
    }

    /// <summary>A service's files as committed: for a canary or blue-green strategy, with the progressive-delivery controller's object.</summary>
    private Func<KubernetesServiceManifest, IReadOnlyList<(string FileName, string Content)>, IReadOnlyList<(string FileName, string Content)>> Adjust(
        EnvironmentConfig config)
        => (svc, files) => RolloutStrategies.For(config, svc.ServiceName) is { IsProgressive: true } strategy
            ? WithStrategy(svc, strategy, config, files)
            : files;

    /// <summary>Clock for <see cref="KubernetesServiceManifest.SecretsUpdated"/>; replaceable in tests.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Sets each service's <see cref="KubernetesServiceManifest.SecretsUpdated"/> in its generated
    /// folder, rewriting the folders where that changes it. A service whose secrets this run changed
    /// (<paramref name="secretsChanged"/>) gets the current time, so the commit changes its pod
    /// template and the controller rolls its pods, which read the new values, as part of applying the
    /// commit. Every other service keeps the value committed already, so it stays unchanged.
    /// </summary>
    private async Task StampSecretsUpdatedAsync(
        IEnumerable<KubernetesServiceManifest> services, IReadOnlySet<string> secretsChanged, EnvironmentConfig config,
        string tree, string environment, CancellationToken ct)
    {
        var now = Clock.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        foreach (var svc in services)
        {
            var updated = secretsChanged.Contains(svc.ServiceName)
                ? now
                : GitOpsTree.SecretsUpdated(Path.Combine(environment, svc.ServiceName));
            if (updated != GitOpsTree.SecretsUpdated(Path.Combine(tree, svc.ServiceName)))
            {
                svc.SecretsUpdated = updated;
                await GitOpsTree.WriteServiceAsync(svc, tree, Adjust(config), ct);
            }
        }
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The Kubernetes target's external backends. Inline isn't listed because it is always
    /// accepted; generate refuses it for a service with secrets, as they'd be committed.
    /// </summary>
    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends => Kubernetes.SupportedSecretBackends;

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
        => Kubernetes.CreateSecretStore(config, storeLogger);

    // ── IDeploymentTarget ─────────────────────────────────────────────────────

    /// <summary>Checks git can read the repository and, when Deployify registers services, that the controller is installed.</summary>
    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var gitops = GetGitOpsConfig(config);
        if (string.IsNullOrWhiteSpace(gitops.RepoUrl))
        {
            return (false, "targetConfig.gitops.repoUrl is not set.");
        }

        if (await MissingToolsAsync(config, gitops.Register, ct) is { } reason)
        {
            return (false, reason);
        }

        try
        {
            GitRunner.CheckRepoUrl(gitops.RepoUrl);
            CheckSettings(config);
        }
        catch (InvalidOperationException ex)
        {
            return (false, ex.Message);
        }

        var (ok, error) = await Git(config).CanReadAsync(gitops.RepoUrl, ct);
        if (!ok || !gitops.Register)
        {
            return (ok, error);
        }

        var cluster = await Kubectl(config).PingAsync(ct);
        if (!cluster.Ok)
        {
            return cluster;
        }

        try
        {
            return await Controller(config).HasCrdAsync(ControllerCrd, ct)
                ? (true, null)
                : (false, $"{ControllerName} is not installed in the cluster (no {ControllerCrd} CRD).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Writes the environment's folder as it will be committed to <c>{output}/gitops/tree</c>:
    /// a folder per service and the controller's objects under <c>_registration/</c>. Contacts nothing.
    /// </summary>
    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await WriteTreeAsync(await GenerateServicesAsync(manifest, config, ct), config, outputDirectory, ct);

    /// <summary>Builds every service folder with <c>kubectl kustomize</c> (offline); without kubectl, only writes them.</summary>
    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        await WriteTreeAsync(services, config, outputDirectory, ct);

        var build = await KubectlAvailableAsync(ct);
        if (!build)
        {
            Logger.LogWarning("kubectl not found - skipping kustomize build.");
        }

        var controller = Controller(config);
        var tree = GitOpsTree.TreeDirectory(outputDirectory);
        var results = new List<ValidationResult>();
        foreach (var svc in services)
        {
            var folder = Path.Combine(tree, svc.ServiceName);
            results.Add(new ValidationResult
            {
                ArtifactName = folder,
                Errors = build ? await controller.BuildKustomizationAsync(folder, ct) : []
            });
        }

        return results;
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => PlanResult.FromDiff(await DiffAsync(manifest, config, outputDirectory, ct));

    /// <summary>
    /// Compares the generated folders with what is committed on the branch: the desired state the
    /// controller works from, not the cluster (drift there is the controller's to report). A
    /// service without a folder is Added, one whose files differ is Changed, and a folder the
    /// manifest no longer has is Removed. When the repository can't be read, every service is Unknown.
    /// </summary>
    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        await WriteTreeAsync(services, config, outputDirectory, ct);

        if (!await GitAvailableAsync(ct))
        {
            return [.. services.Select(s => Unknown(s.ServiceName, "git is not installed"))];
        }

        var gitops = GetGitOpsConfig(config);
        var git = Git(config);
        // Held until the comparison is done: an apply must not change the clone under it, nor it under an apply.
        await using var clone = await git.LockAsync(ct);
        try
        {
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning("Could not read {Repo}: {Message}", gitops.RepoUrl, ex.Message);
            var reason = ex is UnpushedCommitException ? ex.Message : $"could not read the repository: {ex.Message}";
            return [.. services.Select(s => Unknown(s.ServiceName, reason))];
        }

        var tree = GitOpsTree.TreeDirectory(outputDirectory);
        var environment = EnvironmentDirectory(git, RepoPath(config));
        try
        {
            CheckOwner(config, environment, RepoPath(config));
        }
        catch (InvalidOperationException ex)
        {
            return [.. services.Select(s => Unknown(s.ServiceName, ex.Message))];
        }

        // What the commit has, so a service whose secrets didn't change compares equal.
        await StampSecretsUpdatedAsync(services, new HashSet<string>(), config, tree, environment, ct);
        var committed = GitOpsTree.ListServices(environment);
        var entries = new List<DiffEntry>();
        foreach (var svc in services)
        {
            if (!committed.Contains(svc.ServiceName))
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Added });
                continue;
            }

            var changed = GitOpsTree.Compare(tree, environment, svc.ServiceName);
            entries.Add(changed.Count == 0
                ? new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unchanged }
                : new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Changed, Field = "files", NewValue = string.Join(", ", changed) });
        }

        var desired = services.Select(s => s.ServiceName).ToHashSet(StringComparer.Ordinal);
        entries.AddRange(committed.Where(c => !desired.Contains(c)).Select(c => new DiffEntry { ServiceName = c, Kind = DiffKind.Removed }));
        return entries;

        static DiffEntry Unknown(string service, string reason)
            => new() { ServiceName = service, Kind = DiffKind.Unknown, Reason = reason };
    }

    /// <summary>
    /// Puts secrets in their backend, commits the folders plan wrote and pushes them, then
    /// registers each service with the controller and, when configured, waits until it has
    /// applied the commit. Services the manifest no longer has stay in the repository; prune
    /// removes them.
    /// </summary>
    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        var tree = GitOpsTree.TreeDirectory(outputDirectory);
        if (services.Any(s => !Directory.Exists(Path.Combine(tree, s.ServiceName))))
        {
            return Fail(services, $"Generated files not found in {tree}. Run 'deployify plan' first.");
        }

        if (await MissingToolsAsync(config, NeedsKubectl(config, services), ct) is { } reason)
        {
            return Fail(services, reason);
        }

        string commit;
        var secretsChanged = new List<KubernetesServiceManifest>();
        var gitops = GetGitOpsConfig(config);
        // Each Secret as it was, to put back when the run fails before the repository has the new
        // version: otherwise the old pods would pick up the new values whenever they restart.
        var secretsBefore = new Dictionary<KubernetesServiceManifest, IReadOnlyDictionary<string, SensitiveValue>>();
        var published = false;
        try
        {
            RequireRepo(config);
            var repoPath = RepoPath(config);

            // What Flagger reports before this deploy, to tell its next analysis from the last one.
            var markers = new Dictionary<string, (bool Watch, string? Marker)>(StringComparer.Ordinal);
            if (gitops.Wait)
            {
                foreach (var svc in services)
                {
                    markers[svc.ServiceName] = await ProgressiveMarkerAsync(config, svc.ServiceName, ct);
                }
            }

            // Secrets first, so the pods find them when the controller starts them.
            var kubectl = Kubectl(config);
            await ClaimSharedNamespaceAsync(config, services, kubectl, ct);
            foreach (var svc in services)
            {
                if (await ReadSecretAsync(kubectl, svc, ct) is { } before)
                {
                    secretsBefore[svc] = before;
                }

                if (await Kubernetes.SyncSecretsAsync(svc, config, kubectl, ct))
                {
                    secretsChanged.Add(svc);
                }
            }

            var git = Git(config);
            // Held through registration, which applies the controller's objects from the clone.
            await using var clone = await git.LockAsync(ct);
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
            var environment = EnvironmentDirectory(git, repoPath);
            GitOpsTree.CheckPlacement(git.CheckoutDirectory, environment);
            CheckOwner(config, environment, repoPath);
            await StampSecretsUpdatedAsync(services, secretsChanged.Select(s => s.ServiceName).ToHashSet(StringComparer.Ordinal),
                config, tree, environment, ct);
            var changed = services.ToDictionary(s => s.ServiceName, s => GitOpsTree.Compare(tree, environment, s.ServiceName), StringComparer.Ordinal);
            await GitOpsTree.CopyIntoAsync(tree, environment, services.Select(s => s.ServiceName), ct);
            await GitOpsTree.ClaimAsync(environment, EnvironmentName(config), ct);

            var created = await git.CommitAsync(repoPath, CommitMessage(config, "update", services.Select(s => s.ServiceName)),
                gitops.AuthorName, gitops.AuthorEmail, ct);
            if (created is null)
            {
                Logger.LogInformation("[git] {Path} is already up to date on {Branch}.", repoPath, gitops.Branch);
            }
            else if (gitops.Push)
            {
                await git.PushAsync(gitops.Branch, ct);
                Logger.LogInformation("[git] Pushed {Commit} to {Branch}.", ArgoCdManifests.Short(created), gitops.Branch);
            }
            else
            {
                await git.MarkUnpushedAsync(created, gitops.Branch, repoPath, ct);
                Logger.LogWarning("[git] Committed {Commit} to {Branch} in {Checkout} without pushing (gitops.push is off). Push it from " +
                                  "there, to {Branch} or to a branch for a pull request: {Controller} applies it once {Branch} has it, and " +
                                  "Deployify doesn't update the clone until the remote has it.",
                    ArgoCdManifests.Short(created), gitops.Branch, git.CheckoutDirectory, gitops.Branch, ControllerName, gitops.Branch);
                if (secretsChanged.Count > 0)
                {
                    Logger.LogWarning("The secrets of {Services} are changed in the cluster already, not when the commit is merged: " +
                                      "their pods read the new values if they restart before {Controller} applies it.",
                        string.Join(", ", secretsChanged.Select(s => s.ServiceName)), ControllerName);
                }
            }

            // From here the repository holds what the Secrets go with (or, with push off, the
            // commit a pipeline will push): a later failure leaves them as they are.
            published = true;

            commit = created ?? await git.HeadAsync(ct) ?? throw new InvalidOperationException("The branch has no commit.");
            foreach (var (service, marker) in markers)
            {
                // Flagger also analyses again when only the service's Secret changed.
                Expect(config, service, commit, marker,
                    (created is not null && ChangesWorkload(changed[service])) || secretsChanged.Any(s => s.ServiceName == service));
            }

            if (gitops.Register)
            {
                await RegisterAsync(config, environment, services, ct);
            }
        }
        catch (OperationCanceledException) when (!published)
        {
            await PutSecretsBackAsync(config, secretsBefore.Where(s => secretsChanged.Contains(s.Key)));
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!published)
            {
                await PutSecretsBackAsync(config, secretsBefore.Where(s => secretsChanged.Contains(s.Key)));
            }

            return Fail(services, ex.Message);
        }

        var names = services.Select(s => RegistrationName(config, s.ServiceName)).ToList();
        if (gitops.Register || gitops.Wait)
        {
            await RefreshAsync(Controller(config), config, names, ct);
        }

        var wontSync = ControllerWontSyncReason(config);
        var results = gitops.Wait && gitops.Push && wontSync is null
            ? await WaitAsync(config, services, commit, ct)
            : [.. services.Select(s => Succeeded(s, commit))];

        if (gitops.Wait && !gitops.Push)
        {
            Logger.LogWarning("Not waiting for {Controller}: the commit wasn't pushed.", ControllerName);
        }
        else if (gitops.Wait && wontSync is not null)
        {
            Logger.LogWarning("Not waiting for {Controller}: {Reason}.", ControllerName, wontSync);
        }

        return results;

        DeploymentResult Succeeded(KubernetesServiceManifest svc, string sha)
            => new() { ServiceName = svc.ServiceName, DeploymentId = $"commit/{ArgoCdManifests.Short(sha)}", Success = true };
    }

    /// <summary>
    /// With kubernetes.namespace, claims the namespace for the environment before anything of it is written
    /// there, and stops when another environment has it or one of the services would take over an object
    /// that isn't the environment's (<see cref="KubernetesSharedNamespace"/>). Only when the run talks to the
    /// cluster anyway (<see cref="NeedsKubectl"/>): with registration off and no secrets to put there, the
    /// controller alone writes to the namespace, and the claim is left to the next run that does.
    /// </summary>
    private protected static async Task ClaimSharedNamespaceAsync(
        EnvironmentConfig config, IReadOnlyList<KubernetesServiceManifest> services, KubectlRunner kubectl, CancellationToken ct)
    {
        if (!KubernetesConfig(config).SharedNamespace || !NeedsKubectl(config, services))
        {
            return;
        }

        foreach (var svc in services)
        {
            await KubernetesDeploymentTarget.EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
        }
    }

    /// <summary>The values of the service's out-of-band Secret, or null when it has none or it can't be read.</summary>
    private async Task<IReadOnlyDictionary<string, SensitiveValue>?> ReadSecretAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, CancellationToken ct)
    {
        if (!svc.UsesSecretRefs || svc.UsesKeyVaultCsi)
        {
            return null;
        }

        try
        {
            return await kubectl.GetSecretDataAsync(svc.Namespace, KubernetesManifestGenerator.SecretName(svc), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning("Could not read the Secret of {Name} ({Message}); if the deploy fails it can't be put back.",
                svc.ServiceName, ex.Message);
            return null;
        }
    }

    /// <summary>Applies the Secrets' earlier values again. Best effort: the run has failed already.</summary>
    private async Task PutSecretsBackAsync(
        EnvironmentConfig config, IEnumerable<KeyValuePair<KubernetesServiceManifest, IReadOnlyDictionary<string, SensitiveValue>>> secrets)
    {
        var kubectl = Kubectl(config);
        foreach (var (svc, values) in secrets)
        {
            var name = KubernetesManifestGenerator.SecretName(svc);
            try
            {
                // Not on the run's token: a cancelled run must still undo this.
                await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(svc.Namespace, name, values,
                    new Dictionary<string, string> { ["app"] = svc.ServiceName }), CancellationToken.None);
                Logger.LogWarning("Put the Secret {Namespace}/{Name} back as it was, since the new version wasn't published.",
                    svc.Namespace, name);
            }
            catch (Exception ex)
            {
                Logger.LogError("Could not put the Secret {Namespace}/{Name} back ({Message}): it holds the new values, " +
                                "which the running pods read when they restart.", svc.Namespace, name, ex.Message);
            }
        }
    }

    private static List<DeploymentResult> Fail(IEnumerable<KubernetesServiceManifest> services, string error)
        => [.. services.Select(s => new DeploymentResult { ServiceName = s.ServiceName, Success = false, Error = error })];

    private static string CommitMessage(EnvironmentConfig config, string verb, IEnumerable<string> services)
        => $"deployify: {verb} {config.Name ?? "environment"} ({string.Join(", ", services)})";

    /// <summary>Applies the shared objects, then each service's, from the committed folder.</summary>
    private async Task RegisterAsync(
        EnvironmentConfig config, string environment, IReadOnlyList<KubernetesServiceManifest> services, CancellationToken ct)
    {
        var controller = Controller(config);
        if (!await controller.HasCrdAsync(ControllerCrd, ct))
        {
            throw new InvalidOperationException(
                $"{ControllerName} is not installed in the cluster (no {ControllerCrd} CRD). Install it, or set " +
                "targetConfig.gitops.register to false if its objects are applied another way.");
        }

        var shared = Path.Combine(environment, GitOpsTree.RegistrationFolder, GitOpsTree.EnvironmentFile);
        if (File.Exists(shared))
        {
            await controller.ApplyFileAsync(shared, ct);
        }

        foreach (var svc in services)
        {
            await controller.ApplyFileAsync(GitOpsTree.RegistrationFile(environment, svc.ServiceName), ct);
        }

        Logger.LogInformation("[{Controller}] Registered {Count} service(s) in namespace {Namespace}.",
            ControllerName, services.Count, RegistrationNamespace(config));
    }

    /// <summary>Polls every service's object until all have applied <paramref name="commit"/> (or a later commit) and are healthy, one failed, or time is up.</summary>
    private async Task<List<DeploymentResult>> WaitAsync(
        EnvironmentConfig config, IReadOnlyList<KubernetesServiceManifest> services, string commit, CancellationToken ct)
    {
        var controller = Controller(config);
        var ns = RegistrationNamespace(config);
        var configured = TimeSpan.FromSeconds(Math.Max(1, GetGitOpsConfig(config).WaitTimeoutSeconds));
        // A controller with a deadline of its own reports a failure only once it has passed: wait past it, or
        // a service that failed would show as a timeout instead of the controller's reason.
        if (ControllerTimeout(config) is { } controllerTimeout && controllerTimeout + ControllerVerdictMargin > configured)
        {
            Logger.LogInformation("Waiting up to {Wait}s rather than {Configured}s: {Controller} reports a failure only after its own timeout of {Timeout}s.",
                (int)(controllerTimeout + ControllerVerdictMargin).TotalSeconds, (int)configured.TotalSeconds, ControllerName, (int)controllerTimeout.TotalSeconds);
            configured = controllerTimeout + ControllerVerdictMargin;
        }

        // Canary pauses and blue-green delays run on top of the wait.
        var timeout = configured +
                      services.Select(s => RolloutStrategies.For(config, s.ServiceName).WaitTime).DefaultIfEmpty(TimeSpan.Zero).Max();
        var clock = Stopwatch.StartNew();
        var done = new Dictionary<string, DeploymentResult>(StringComparer.Ordinal);
        var last = new Dictionary<string, string?>(StringComparer.Ordinal);
        // Commits after this one the controllers have been seen at; another push moves the branch on.
        var later = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        while (true)
        {
            foreach (var svc in services.Where(s => !done.ContainsKey(s.ServiceName)))
            {
                HealthObservation seen;
                var fromPods = false;
                try
                {
                    var json = await controller.GetJsonAsync(RegistrationResource, ns, RegistrationName(config, svc.ServiceName), ct);
                    var at = await CommitToJudgeAsync(config, json, commit, later, ct);
                    var reported = Evaluate(json, at);
                    var withPods = await WithNewPodsAsync(config, svc.ServiceName, json, at, reported, ct);
                    fromPods = withPods != reported;
                    seen = await WithProgressiveAsync(config, svc.ServiceName, commit, withPods, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    seen = HealthObservation.Progressing(ex.Message);
                }

                last[svc.ServiceName] = seen.Detail;
                if (seen.State == HealthState.Healthy)
                {
                    Logger.LogInformation("[{Controller}] {Name}: {Detail}", ControllerName, svc.ServiceName, seen.Detail);
                    done[svc.ServiceName] = new DeploymentResult
                    {
                        ServiceName = svc.ServiceName, DeploymentId = $"commit/{ArgoCdManifests.Short(commit)}", Success = true
                    };
                }
                else if (seen.State == HealthState.Failed)
                {
                    done[svc.ServiceName] = new DeploymentResult
                    {
                        ServiceName = svc.ServiceName, Success = false, Error = fromPods ? seen.Detail : $"{ControllerName}: {seen.Detail}"
                    };
                }
            }

            if (done.Count == services.Count)
            {
                break;
            }

            if (clock.Elapsed >= timeout)
            {
                foreach (var svc in services.Where(s => !done.ContainsKey(s.ServiceName)))
                {
                    done[svc.ServiceName] = new DeploymentResult
                    {
                        ServiceName = svc.ServiceName,
                        Success = false,
                        Error = $"{ControllerName} did not finish within {timeout.TotalSeconds:0}s ({last.GetValueOrDefault(svc.ServiceName) ?? "no status"})."
                    };
                }

                break;
            }

            await Task.Delay(PollInterval, ct);
        }

        return [.. services.Select(s => done[s.ServiceName])];
    }

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => _publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var explanations = await Kubernetes.ExplainAsync(manifest, config, ct);
        var gitops = GetGitOpsConfig(config);
        var repoPath = RepoPath(config);
        foreach (var e in explanations)
        {
            e.AdditionalInfo["repository"] = $"{GitRunner.Redact(gitops.RepoUrl)}@{gitops.Branch}:{repoPath}/{e.Name}";
            e.AdditionalInfo["registration"] = $"{RegistrationKind} {RegistrationNamespace(config)}/{RegistrationName(config, e.Name)}";
        }

        return explanations;
    }

    public Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.GetDependenciesAsync(manifest, config, ct);

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>The service folders committed under the environment's path.</summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var gitops = RequireRepo(config);
        if (await MissingToolsAsync(config, needKubectl: false, ct) is { } reason)
        {
            throw new InvalidOperationException(reason);
        }

        var repoPath = RepoPath(config);
        var git = Git(config);
        await using var clone = await git.LockAsync(ct);
        await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
        CheckOwner(config, EnvironmentDirectory(git, repoPath), repoPath);
        return [.. GitOpsTree.ListServices(EnvironmentDirectory(git, repoPath)).Select(s => new ManagedService(s, TargetId: $"{repoPath}/{s}"))];
    }

    /// <summary>
    /// Deletes the service's Application or Kustomization and waits while the controller removes
    /// what it deployed, then removes the folder from the repository and pushes. Without
    /// registration, only the folder goes; the controller's object is left to whoever manages it.
    /// </summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var gitops = RequireRepo(config);
        CheckSettings(config);
        if (await MissingToolsAsync(config, gitops.Register, ct) is { } reason)
        {
            throw new InvalidOperationException(reason);
        }

        var repoPath = RepoPath(config);
        var git = Git(config);
        // Before the controller's object goes: in a folder another environment wrote, it may manage that
        // environment's services, and deleting it would delete them.
        await using (await git.LockAsync(ct))
        {
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
            CheckOwner(config, EnvironmentDirectory(git, repoPath), repoPath);
        }

        if (gitops.Register)
        {
            var name = RegistrationName(config, service);
            var controller = Controller(config);
            // Checked on the object in the cluster, which may predate the settings: it decides what deleting it does.
            if (DeletingMayLeaveItRunning &&
                await controller.GetJsonAsync(RegistrationResource, RegistrationNamespace(config), name, ct) is { } live &&
                WhyDeletingLeavesItRunning(live) is { } leftRunning)
            {
                throw new InvalidOperationException(
                    $"Not removing {service}: {leftRunning} Nothing was changed.");
            }

            await controller.DeleteAsync(RegistrationResource, RegistrationNamespace(config), name, s_deleteTimeout, ct);
            Logger.LogInformation("[{Controller}] Deleted {Kind} {Namespace}/{Name}.", ControllerName, RegistrationKind,
                RegistrationNamespace(config), name);
            if (KubernetesConfig(config).SharedNamespace)
            {
                // No namespace of its own goes with the controller's objects: what Deployify wrote beside
                // them (the service's Secret) is deleted as the Kubernetes target deletes a service.
                await Kubernetes.DeleteServiceAsync(config, service, options, ct);
            }
        }
        else
        {
            Logger.LogWarning("gitops.register is off: remove the {Kind} for {Name} where it is managed, or {Controller} will report its folder missing.",
                RegistrationKind, service, ControllerName);
        }

        // Held again only now: the controller's delete above can take minutes and doesn't touch the clone.
        await using var clone = await git.LockAsync(ct);
        await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
        CheckOwner(config, EnvironmentDirectory(git, repoPath), repoPath);
        await GitOpsTree.RemoveAsync(EnvironmentDirectory(git, repoPath), service, ct);
        var commit = await git.CommitAsync(repoPath, CommitMessage(config, "remove", [service]), gitops.AuthorName, gitops.AuthorEmail, ct);
        if (commit is not null && gitops.Push)
        {
            await git.PushAsync(gitops.Branch, ct);
        }
        else if (commit is not null)
        {
            await git.MarkUnpushedAsync(commit, gitops.Branch, repoPath, ct);
        }

        Logger.LogInformation("[git] Removed {Path}/{Name}{Pushed}.", repoPath, service, commit is not null && gitops.Push ? " and pushed" : string.Empty);
    }

    /// <summary>
    /// With kubernetes.namespace and registration on, once every service is gone: as the Kubernetes
    /// target, the volumes of services removed before (with --volumes) and the namespace's claim, so
    /// another environment may use it. Otherwise nothing: the controller removed the services' namespaces.
    /// </summary>
    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(
        EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => KubernetesConfig(config).SharedNamespace && GetGitOpsConfig(config).Register
            ? await Kubernetes.DestroyEnvironmentAsync(config, options, ct)
            : [];

    public async Task<IReadOnlyList<string>> DescribeKeptAsync(
        EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => [.. await Kubernetes.DescribeKeptAsync(config, options, ct), $"the services' history in {GitRunner.Redact(GetGitOpsConfig(config).RepoUrl)}"];
}
