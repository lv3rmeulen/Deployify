using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Helm;

/// <summary>
/// Kubernetes, delivered as Helm releases. Every service becomes a chart (the Kubernetes target's
/// manifests, templated) installed as release <c>{service}</c> in namespace
/// <c>{namespacePrefix}-{service}</c>, or, with kubernetes.namespace, in that one namespace
/// (see <see cref="KubernetesSharedNamespace"/>). Cluster and manifest settings come from
/// targetConfig["kubernetes"]; secrets are synced exactly as the Kubernetes target does.
/// </summary>
public sealed class HelmDeploymentTarget : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IJobTarget,
    IServiceLogSource, IResourceSourceProvider
{
    private readonly IPublisher _publisher;
    private readonly ILogger _logger;
    private readonly IProcessRunner _processes;
    private readonly KubernetesManifestGenerator _generator;
    private readonly HelmChartWriter _charts = new();

    /// <summary>
    /// The Kubernetes target does the parts that are the same with or without Helm: secret
    /// backends, namespaces, health and the destroy bookkeeping.
    /// </summary>
    internal KubernetesDeploymentTarget Kubernetes { get; }

    private readonly KubernetesTrafficShifter _shifter;

    /// <summary>A service's out-of-band Secret before the rollout; in memory only, never journaled.</summary>
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, SensitiveValue>> _secretBefore = new();

    public HelmDeploymentTarget(IPublisher publisher, ILoggerFactory loggers)
        : this(publisher, loggers, ProcessRunner.Default)
    {
    }

    internal HelmDeploymentTarget(IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes)
    {
        _publisher = publisher;
        _logger = loggers.CreateLogger<HelmDeploymentTarget>();
        _generator = new KubernetesManifestGenerator(_logger);
        _processes = processes;
        Kubernetes = new KubernetesDeploymentTarget(publisher, loggers.CreateLogger<KubernetesDeploymentTarget>())
        {
            Processes = processes
        };
        _shifter = new KubernetesTrafficShifter(_logger);
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.Helm;
    public string DisplayName => "Helm (Kubernetes)";

    /// <summary>
    /// Jobs run as plain Kubernetes Jobs (kubectl), not as Helm releases: a run is a one-off with
    /// nothing to upgrade or roll back, and a release per run would only pile up history. A job that
    /// used to run as a service first has that service's release uninstalled: the Kubernetes target's
    /// job run deletes the old Deployment and what carries Deployify's label, but Helm relabels what
    /// it installs, so the Service, an Ingress (the service stayed public) and the release record
    /// would stay. Its volumes are kept (<c>helm.sh/resource-policy: keep</c>).
    /// </summary>
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        if (await MissingToolsAsync(ct) is { } missing)
        {
            return JobRunResult.Failed(missing);
        }

        var cfg = KubernetesDeploymentTarget.GetConfig(request.Config);
        var ns = KubernetesManifestGenerator.NamespaceFor(cfg, request.Job);
        try
        {
            var helm = Helm(request.Config);
            // In a shared namespace a release of that name may be someone else's: only the environment's
            // own (its objects have the environment's label) is uninstalled.
            if (await helm.StatusAsync(request.Job, ns, ct) is not null &&
                (!cfg.SharedNamespace || (await KubernetesSharedNamespace.FindAsync(Kubectl(request.Config), cfg, ct)).Services.Contains(request.Job)))
            {
                // helm uninstall takes a release in any state, a pending one included.
                await TrackAsync($"{ns}/{request.Job}", () => helm.UninstallAsync(request.Job, ns, ct));
                request.OnProgress?.Invoke($"uninstalled release {ns}/{request.Job} from when it ran as a service");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        return await Kubernetes.RunJobAsync(request, ct);
    }

    /// <summary>The release's pods are the Kubernetes target's: same labels, same namespace.</summary>
    public IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(EnvironmentConfig config, ServiceLogQuery query, CancellationToken ct = default)
        => Kubernetes.ReadLogsAsync(config, query, ct);

    /// <summary>
    /// The environment's Deployments and pods, for <c>deployify dashboard</c>, as on the Kubernetes target.
    /// Helm labels what it installs <c>managed-by: Helm</c>, so the objects are selected by either label;
    /// only those in the environment's own namespaces, which stay Deployify's, are shown. Stopping a service
    /// scales its Deployment to zero until it is started or the next deploy.
    /// </summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    {
        var logger = loggers.CreateLogger<KubernetesResourceSource>();
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        // In a shared namespace other teams' releases carry managed-by: Helm too: the environment's label tells them apart.
        return new KubernetesResourceSource(cfg, new KubectlRunner(cfg, logger, _processes), options, logger,
            platform: "Helm",
            objectSelector: cfg.SharedNamespace ? KubernetesSharedNamespace.Selector(cfg) : KubectlRunner.ManagedByDeployifyOrHelmSelector);
    }

    // ── Configuration and tools ──────────────────────────────────────────────

    internal static HelmTargetConfig GetHelmConfig(EnvironmentConfig config)
        => config.TargetConfig.TryGetValue("helm", out var raw) && raw is JsonElement el
            ? el.Deserialize<HelmTargetConfig>(TargetConfigJsonOptions.Default) ?? new HelmTargetConfig()
            : new HelmTargetConfig();

    private HelmRunner Helm(EnvironmentConfig config)
        => new(KubernetesDeploymentTarget.GetConfig(config), GetHelmConfig(config), _logger, _processes);

    private KubectlRunner Kubectl(EnvironmentConfig config)
        => new(KubernetesDeploymentTarget.GetConfig(config), _logger, _processes);

    private Task<bool> HelmAvailableAsync(CancellationToken ct) => HelmRunner.IsAvailableAsync(_processes, ct);

    private Task<bool> KubectlAvailableAsync(CancellationToken ct) => KubectlRunner.IsAvailableAsync(_processes, ct);

    /// <summary>Why helm and kubectl can't be used right now, or null when both are on PATH.</summary>
    /// <summary>
    /// Why the tools can't be used right now, or null when they can: helm and kubectl on PATH and,
    /// with <paramref name="diff"/>, the helm-diff plugin. Ping, plan, diff and deploying need the plugin:
    /// without it no installed service can be compared, so plan, drift checks and prune would never
    /// work, and a deploy couldn't be checked first. Rolling back and removing don't, so a failed deploy
    /// can always be undone.
    /// </summary>
    private async Task<string?> MissingToolsAsync(CancellationToken ct, bool diff = false)
    {
        var missing = new List<string>();
        if (!await HelmAvailableAsync(ct))
        {
            missing.Add("helm");
        }

        if (!await KubectlAvailableAsync(ct))
        {
            missing.Add("kubectl");
        }

        if (missing.Count > 0)
        {
            return $"The Helm target needs {string.Join(" and ", missing)} on PATH.";
        }

        return diff && await HelmRunner.DiffPluginProblemAsync(_processes, ct) is { } plugin
            ? $"The Helm target needs {plugin}"
            : null;
    }

    private async Task RequireToolsAsync(CancellationToken ct, bool diff = false)
    {
        if (await MissingToolsAsync(ct, diff) is { } reason)
        {
            throw new InvalidOperationException(reason);
        }
    }

    /// <summary>The Kubernetes target's services, with names Helm can use as release names.</summary>
    private async Task<IReadOnlyList<KubernetesServiceManifest>> GenerateServicesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct)
    {
        // The Kubernetes target's generator checks the names first (DNS labels, namespace length).
        var services = await _generator.GenerateAsync(manifest, config, KubernetesDeploymentTarget.GetConfig(config), ct);
        CheckReleaseNames(services.Select(s => s.ServiceName));
        return services;
    }

    /// <summary>
    /// The longest release name Helm accepts. Helm keeps a release as a Secret named
    /// <c>sh.helm.release.v1.{name}.v{revision}</c> and labels its objects with the name, so it allows
    /// 53 characters where Kubernetes names allow 63.
    /// </summary>
    internal const int MaxReleaseName = 53;

    /// <summary>
    /// Throws, listing every one, when a service's name is too long for a release: otherwise generate,
    /// validate and plan passed, and only <c>helm upgrade --install</c> refused it, at apply.
    /// </summary>
    internal static void CheckReleaseNames(IEnumerable<string> services)
    {
        var problems = services
            .Where(name => name.Length > MaxReleaseName)
            .Select(name => $"'{name}' is {name.Length} characters; it names the service's Helm release, and Helm allows " +
                            $"{MaxReleaseName}. Rename the resource in the AppHost.")
            .ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }
    }

    private async Task<KubernetesServiceManifest> FindServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct)
        => (await GenerateServicesAsync(manifest, config, ct)).FirstOrDefault(s => s.ServiceName == service)
           ?? throw new InvalidOperationException($"'{service}' is not a Kubernetes service in this manifest.");

    private async Task<List<string>> WriteChartsAsync(
        IReadOnlyList<KubernetesServiceManifest> services, EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        var helm = GetHelmConfig(config);
        var paths = new List<string>();
        foreach (var svc in services)
        {
            paths.AddRange(await _charts.WriteChartAsync(svc, outputDirectory, helm.ChartVersion, ct, helm.ChartVersionFromContent));
        }

        return paths;
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends => Kubernetes.SupportedSecretBackends;

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
        => Kubernetes.CreateSecretStore(config, storeLogger);

    // ── IDeploymentTarget ─────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        if (await MissingToolsAsync(ct, diff: true) is { } reason)
        {
            return (false, reason);
        }

        return await Kubernetes.PingAsync(config, ct);
    }

    /// <summary>Writes one chart per service to <c>{output}/helm/{service}</c>. Contacts nothing.</summary>
    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => await WriteChartsAsync(await GenerateServicesAsync(manifest, config, ct), config, outputDirectory, ct);

    /// <summary>
    /// Writes every chart, runs <c>helm lint</c> on it, then renders it (<c>helm template</c>) and checks
    /// the objects against the cluster as the Kubernetes target checks its files: a server-side dry run
    /// when the namespace exists, otherwise a client-side one. Without helm, only writes the charts;
    /// without kubectl or a reachable cluster, only lints them.
    /// </summary>
    /// <remarks>
    /// <c>helm lint</c> checks the chart's form, not what the API server will accept: a bad resource
    /// quantity, a label that is too long or a field of the wrong type would pass it and fail the
    /// <c>helm upgrade</c> during the deploy.
    /// </remarks>
    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        await WriteChartsAsync(services, config, outputDirectory, ct);

        var lint = await HelmAvailableAsync(ct);
        if (!lint)
        {
            _logger.LogWarning("helm not found - skipping helm lint and the dry run.");
        }

        IReadOnlyList<string>? namespaces = null;
        if (lint && await KubectlAvailableAsync(ct))
        {
            try
            {
                var cfg = KubernetesDeploymentTarget.GetConfig(config);
                if (cfg.SharedNamespace)
                {
                    // The namespace isn't Deployify's to create, so it is there: asking for its claim
                    // only finds out whether the cluster can be reached.
                    await KubernetesSharedNamespace.OwnerAsync(Kubectl(config), cfg.Namespace!.Trim(), ct);
                    namespaces = [cfg.Namespace!.Trim()];
                }
                else
                {
                    namespaces = await Kubectl(config).GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Cluster not reachable - skipping the dry run, only helm lint ran: {Reason}", ex.Message);
            }
        }
        else if (lint)
        {
            _logger.LogWarning("kubectl not found - skipping the dry run, only helm lint ran.");
        }

        var helm = Helm(config);
        var results = new List<ValidationResult>();
        foreach (var svc in services)
        {
            var chart = HelmChartWriter.ChartDirectory(outputDirectory, svc.ServiceName);
            var errors = lint ? await helm.LintAsync(chart, ct) : [];
            if (errors.Count == 0 && namespaces is not null)
            {
                errors = await DryRunAsync(helm, Kubectl(config), svc, chart,
                    namespaces.Contains(svc.Namespace, StringComparer.OrdinalIgnoreCase), ct);
            }

            results.Add(new ValidationResult { ArtifactName = chart, Errors = errors });
        }

        return results;
    }

    /// <summary>The objects the chart renders to, through <c>kubectl apply --dry-run</c>.</summary>
    private static async Task<IReadOnlyList<string>> DryRunAsync(
        HelmRunner helm, KubectlRunner kubectl, KubernetesServiceManifest svc, string chart, bool namespaceExists, CancellationToken ct)
    {
        string rendered;
        try
        {
            rendered = await helm.TemplateAsync(svc.ServiceName, chart, svc.Namespace, ct);
        }
        catch (InvalidOperationException ex)
        {
            return [ex.Message];
        }

        // Before a first deploy the namespace isn't there; the server would refuse every object in it.
        return await kubectl.ValidateYamlAsync(rendered, ct, namespaceExists);
    }

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
        => PlanResult.FromDiff(await DiffAsync(manifest, config, outputDirectory, ct));

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        await WriteChartsAsync(services, config, outputDirectory, ct);
        return await CompareWithClusterAsync(services,
            KubernetesDeploymentTarget.JobNamespaces(manifest, KubernetesDeploymentTarget.GetConfig(config)), config, outputDirectory, ct);
    }

    /// <summary>
    /// Compares with the cluster as the Kubernetes target does, reading only Deployify's own namespaces:
    /// a service whose namespace isn't there, or that has no release in it, is Added; one with a release
    /// is compared with helm-diff (Unchanged or Changed), or Unknown when that isn't possible. Every
    /// Deployify namespace of a service the manifest no longer has is Removed, which is what prune
    /// deletes. When the namespaces can't be listed (an unreachable cluster), every service is Unknown.
    /// </summary>
    /// <remarks>
    /// Releases are listed one namespace at a time. Helm keeps them as Secrets, so
    /// <c>helm list --all-namespaces</c> needs the right to list Secrets across the whole cluster, which
    /// a deployer scoped to its own namespaces doesn't have; it would fail, and every service would look
    /// unreachable.
    /// </remarks>
    private async Task<List<DiffEntry>> CompareWithClusterAsync(
        IReadOnlyList<KubernetesServiceManifest> services, IReadOnlyCollection<string> jobNamespaces, EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        var entries = new List<DiffEntry>();
        if (await MissingToolsAsync(ct, diff: true) is { } missing)
        {
            entries.AddRange(services.Select(s => new DiffEntry
            {
                ServiceName = s.ServiceName, Kind = DiffKind.Unknown, Reason = missing
            }));
            return entries;
        }

        var helm = Helm(config);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        // Deployed: by namespace of its own, the service's namespace is there; in a shared namespace
        // (kubernetes.namespace), objects with the environment's label and the service's app are.
        IReadOnlyList<string> owned;
        try
        {
            owned = cfg.SharedNamespace
                ? (await KubernetesSharedNamespace.FindAsync(Kubectl(config), cfg, ct)).Services
                : await Kubectl(config).GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return KubernetesDeploymentTarget.Unreachable(services, ex);
        }

        var ownedSet = owned.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var svc in services)
        {
            if (!ownedSet.Contains(cfg.SharedNamespace ? svc.ServiceName : svc.Namespace))
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Added });
                continue;
            }

            IReadOnlyList<HelmRelease> releases;
            try
            {
                releases = await helm.ListAsync(svc.Namespace, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unknown, Reason = ex.Message });
                continue;
            }

            // The namespace is there, but no release yet (an apply that stopped before helm ran).
            if (!releases.Any(r => r.Name == svc.ServiceName))
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Added });
                continue;
            }

            var diff = await helm.DiffAsync(svc.ServiceName, HelmChartWriter.ChartDirectory(outputDirectory, svc.ServiceName),
                svc.Namespace, ct);
            if (diff.Kind == KubectlDiffKind.Failed)
            {
                entries.Add(new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unknown, Reason = diff.Text });
                continue;
            }

            // Secrets outside the chart (an external backend) change without the release changing.
            string? secretChange, stopped;
            try
            {
                secretChange = await Kubernetes.DescribeSecretChangeAsync(svc, config, Kubectl(config), ct, includeInline: false);
                stopped = await KubernetesAutoscaler.DescribeStoppedAsync(Kubectl(config), svc, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries.Add(new DiffEntry
                {
                    ServiceName = svc.ServiceName, Kind = DiffKind.Unknown, Reason = $"could not read its secrets: {ex.Message}"
                });
                continue;
            }

            entries.Add(diff.Kind == KubectlDiffKind.Same && secretChange is null && stopped is null
                ? new DiffEntry { ServiceName = svc.ServiceName, Kind = DiffKind.Unchanged }
                : new DiffEntry
                {
                    ServiceName = svc.ServiceName, Kind = DiffKind.Changed, Field = "release",
                    NewValue = string.Join("\n", new[] { diff.Text, secretChange ?? "", stopped ?? "" }.Where(t => t.Length > 0))
                });
        }

        // A run-once job runs in a namespace of its own too: it is wanted, not a service that left. In a
        // shared namespace both go by their names (jobNamespaces then holds the jobs' names).
        var desiredNs = services.Select(s => cfg.SharedNamespace ? s.ServiceName : s.Namespace).Concat(jobNamespaces)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefix = cfg.SharedNamespace ? "" : cfg.NamespacePrefix + "-";
        foreach (var ns in owned.Where(ns => !desiredNs.Contains(ns)))
        {
            entries.Add(new DiffEntry
            {
                ServiceName = ns.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? ns[prefix.Length..] : ns,
                Kind = DiffKind.Removed
            });
        }

        return entries;
    }

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        if (await MissingToolsAsync(ct, diff: true) is { } reason)
        {
            return [.. services.Select(s => new DeploymentResult { ServiceName = s.ServiceName, Success = false, Error = reason })];
        }

        var results = new List<DeploymentResult>();
        foreach (var svc in services)
        {
            var error = await InstallAsync(svc, config, outputDirectory, ct);
            results.Add(error is null
                ? new DeploymentResult { ServiceName = svc.ServiceName, DeploymentId = $"release/{svc.Namespace}/{svc.ServiceName}", Success = true }
                : new DeploymentResult { ServiceName = svc.ServiceName, Success = false, Error = error });
        }

        return results;
    }

    /// <summary>
    /// Deploys one service from the chart plan wrote: namespace first (Helm keeps its release
    /// record there), then secrets to their backend, then <c>helm upgrade --install</c>. Pods are
    /// restarted when only out-of-band secret values changed, which Helm can't see. Returns the
    /// error, or null on success.
    /// </summary>
    private async Task<string?> InstallAsync(
        KubernetesServiceManifest svc, EnvironmentConfig config, string outputDirectory, CancellationToken ct)
    {
        var chart = HelmChartWriter.ChartDirectory(outputDirectory, svc.ServiceName);
        if (!File.Exists(Path.Combine(chart, "Chart.yaml")))
        {
            return $"Chart not found: {chart}. Run 'deployify plan' first.";
        }

        try
        {
            var kubectl = Kubectl(config);
            // Before the namespace is labelled as this service's: see KubernetesNamespaces.Conflict. In a
            // shared namespace, claims it for the environment instead.
            await KubernetesDeploymentTarget.EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
            if (svc.SharedNamespace)
            {
                await EnsureReleaseIsOursAsync(config, svc, kubectl, ct);
            }

            await KubernetesDeploymentTarget.EnsureServiceNamespaceAsync(svc, kubectl, ct);

            // Before anything is written: a release that can't be upgraded yet stops here.
            await RecoverInterruptedReleaseAsync(config, svc.ServiceName, svc.Namespace, ct);
            var secretsChanged = await Kubernetes.SyncSecretsAsync(svc, config, kubectl, ct);
            // An inline Secret is part of the chart: a new version after the upgrade means new values.
            var inlineBefore = await KubernetesDeploymentTarget.InlineSecretVersionAsync(svc, kubectl, ct);
            var pods = await KubernetesAutoscaler.BeforeApplyAsync(kubectl, svc, ct);
            var result = await TrackAsync($"{svc.Namespace}/{svc.ServiceName}",
                () => Helm(config).UpgradeInstallAsync(svc.ServiceName, chart, svc.Namespace, ct));
            if (!result.Ok)
            {
                return result.ErrorOrOutput.Trim();
            }

            // Helm's merge leaves a key behind that an earlier chart held as stringData (or that came
            // from a client-side apply, with kubectl's last-applied annotation): remove them.
            if (svc.WritesSecretManifest)
            {
                await KubernetesOwnedSecret.RemoveStaleAsync(kubectl, svc.Namespace, KubernetesManifestGenerator.SecretName(svc),
                    KubernetesOwnedSecret.InlineValues(svc).Keys, ct);
            }

            secretsChanged |= await KubernetesDeploymentTarget.InlineSecretChangedAsync(svc, kubectl, inlineBefore, ct);
            _logger.LogInformation("[helm] {Name}: release {Namespace}/{Name} upgraded.", svc.ServiceName, svc.Namespace, svc.ServiceName);
            if (secretsChanged && await kubectl.RolloutRestartAsync(svc.ServiceName, svc.Namespace, ct) is { } reason)
            {
                _logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted: {Reason}", svc.ServiceName, reason);
            }

            // The first chart without spec.replicas takes away the number an earlier one set, which leaves one pod.
            await KubernetesAutoscaler.KeepPodsAsync(kubectl, svc, pods, ct);
            return await Kubernetes.CheckAdmissionAsync(kubectl, svc, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// In a shared namespace, throws when a release named like the service is there but isn't the
    /// environment's (nothing of the service carries its label): <c>helm upgrade --install</c> would
    /// otherwise upgrade another team's release with this chart. A release still pending is let through:
    /// it can be this environment's first install, stopped before anything was written, and
    /// <see cref="RecoverInterruptedReleaseAsync"/> deals with it.
    /// </summary>
    private async Task EnsureReleaseIsOursAsync(
        EnvironmentConfig config, KubernetesServiceManifest svc, KubectlRunner kubectl, CancellationToken ct)
    {
        if (await Helm(config).StatusAsync(svc.ServiceName, svc.Namespace, ct) is not { IsPending: false })
        {
            return;
        }

        var (services, dataOnly) = await KubernetesSharedNamespace.FindAsync(kubectl, KubernetesDeploymentTarget.GetConfig(config), ct);
        if (!services.Contains(svc.ServiceName) && !dataOnly.Contains(svc.ServiceName))
        {
            throw new InvalidOperationException(
                $"Namespace {svc.Namespace} already has a Helm release named {svc.ServiceName} that isn't environment " +
                $"'{svc.EnvironmentName}''s (none of its objects has the {KubernetesSharedNamespace.EnvironmentLabel} label), " +
                $"so it isn't upgraded with this service's chart. Rename the service in the AppHost, or, if it is left over, " +
                $"helm uninstall {svc.ServiceName} --namespace {svc.Namespace}");
        }
    }

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
        => _publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var explanations = await Kubernetes.ExplainAsync(manifest, config, ct);
        foreach (var e in explanations)
        {
            e.AdditionalInfo["release"] = $"{e.AdditionalInfo.GetValueOrDefault("namespace", "?")}/{e.Name}";
            e.AdditionalInfo["chart"] = $"{HelmChartWriter.ChartsFolder}/{e.Name}";
        }

        return explanations;
    }

    public Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.GetDependenciesAsync(manifest, config, ct);

    // ── Rollout (health-gated apply) ──────────────────────────────────────────
    //
    // The health gate watches the Deployment's generation, as on the Kubernetes target; the Helm
    // revision the service ran before is kept in the snapshot, and a rollback is helm rollback.

    private const string NamespaceKey = "namespace";
    private const string ReleaseStatusKey = "releaseStatus";

    /// <summary>Set when this rollout's version of the service is autoscaled, so its number of pods can change at any moment.</summary>
    private const string AutoscaledKey = "autoscaled";

    // ── Interrupted helm operations ───────────────────────────────────────────

    /// <summary>The time a pending revision's age is measured from. Replaced in tests.</summary>
    internal Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// Releases ({namespace}/{service}) whose helm operation this process started and then killed (a
    /// cancelled run, or a rollback that ran out of time): no helm is still at work on them.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _interrupted = new();

    /// <summary>Runs a helm operation that changes the release, remembering the release when it's cancelled.</summary>
    private async Task<T> TrackAsync<T>(string release, Func<Task<T>> operation)
    {
        try
        {
            return await operation();
        }
        catch (OperationCanceledException)
        {
            // ProcessRunner killed helm, which leaves the release pending-*.
            _interrupted[release] = true;
            throw;
        }
    }

    private Task TrackAsync(string release, Func<Task> operation)
        => TrackAsync(release, async () =>
        {
            await operation();
            return true;
        });

    /// <summary>
    /// Ends an install, upgrade or rollback that never finished, so Helm lets the release change
    /// again. A killed helm leaves the release pending-*, and Helm then refuses every upgrade with
    /// "another operation (install/upgrade/rollback) is in progress" until someone rolls it back by
    /// hand. Runs only within a deploy, under the environment's lock, so no other Deployify run is at
    /// work on the release. One this process interrupted itself is ended at once; any other only once
    /// it has been pending longer than one helm operation can run, so a helm a killed CI job left
    /// running, or one started by hand, is never cut short. An upgrade or rollback goes back to the
    /// last revision that finished; a first install that never finished is uninstalled (its volumes
    /// stay: their claims carry <c>helm.sh/resource-policy: keep</c>).
    /// </summary>
    private async Task RecoverInterruptedReleaseAsync(EnvironmentConfig config, string service, string ns, CancellationToken ct)
    {
        var helm = Helm(config);
        if (await helm.StatusAsync(service, ns, ct) is not { IsPending: true } release)
        {
            return;
        }

        var key = $"{ns}/{service}";
        var history = await helm.HistoryAsync(service, ns, ct);
        var back = history.LastOrDefault(r => r.Revision < release.Revision && r.Status == "deployed")
                   ?? history.LastOrDefault(r => r.Revision < release.Revision && r.Status == "superseded");
        var install = back is null && release.Status == "pending-install";
        var fix = back is not null ? $"helm rollback {service} {back.Revision} --namespace {ns}"
            : install ? $"helm uninstall {service} --namespace {ns}"
            : null;

        if (!_interrupted.ContainsKey(key))
        {
            var limit = GetHelmConfig(config).OperationTimeout;
            var started = history.LastOrDefault(r => r.Revision == release.Revision)?.Updated;
            var age = started is { } at ? Clock() - at : (TimeSpan?)null;
            if (age is not { } pendingFor || pendingFor < limit)
            {
                throw new InvalidOperationException(
                    $"Release {key} is {release.Status} (revision {release.Revision}" +
                    (age is { } a ? $", started {Describe(a)} ago" : "") +
                    "), so another helm operation may still be running. Deployify ends it once it has been pending " +
                    $"for {Describe(limit)} (helm.timeout with helm.wait, else Helm's default); deploy again then" +
                    (fix is null ? ", or look at 'helm history' to end it now." : $", or end it now with '{fix}'."));
            }
        }

        if (back is not null)
        {
            await TrackAsync(key, () => helm.RollbackAsync(service, ns, back.Revision, ct));
            _logger.LogWarning("Release {Release} was left {Status} by an interrupted helm; rolled it back to revision {Revision}.",
                key, release.Status, back.Revision);
        }
        else if (install)
        {
            await TrackAsync(key, () => helm.UninstallAsync(service, ns, ct));
            _logger.LogWarning("Release {Release} was left pending-install by an interrupted helm; uninstalled it, keeping its volumes.", key);
        }
        else
        {
            throw new InvalidOperationException(
                $"Release {key} is {release.Status} (revision {release.Revision}) and has no finished revision to go back to " +
                $"(helm.historyMax may have dropped it). Look at 'helm history {service} --namespace {ns}' and end it by hand.");
        }

        _interrupted.TryRemove(key, out _);

        static string Describe(TimeSpan t)
            => t.TotalMinutes >= 1
                ? $"{(int)t.TotalMinutes} min" + (t.Seconds > 0 ? $" {t.Seconds} s" : "")
                : $"{Math.Max(0, (int)t.TotalSeconds)} s";
    }

    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
        => await MissingToolsAsync(ct);

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Records the release's current revision and the versions of its Vault or Key Vault secrets (in the
    /// journal) and, for services whose Secret lives outside the chart, that Secret's values (in memory only).
    /// </summary>
    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var svc = await FindServiceAsync(manifest, config, service, ct);
        await RequireToolsAsync(ct, diff: true);

        IReadOnlyDictionary<string, SensitiveValue>? secret = null;
        if (svc.UsesSecretRefs && !svc.UsesKeyVaultCsi)
        {
            try
            {
                secret = await Kubectl(config).GetSecretDataAsync(svc.Namespace, $"{service}-secrets", ct);
                if (secret is not null)
                {
                    _secretBefore[$"{svc.Namespace}/{service}"] = secret;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Could not read the Secret of {Name} ({Message}); a rollback will not restore it.",
                    service, ex.Message);
            }
        }

        // A revision left pending isn't one to go back to: end it first, so the snapshot is one that finished.
        await RecoverInterruptedReleaseAsync(config, service, svc.Namespace, ct);
        var release = await Helm(config).StatusAsync(service, svc.Namespace, ct);
        var data = new Dictionary<string, string> { [NamespaceKey] = svc.Namespace };
        if (release is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false, Data = data };
        }

        data[ReleaseStatusKey] = release.Status;
        if (svc.Autoscaler is not null)
        {
            data[AutoscaledKey] = "true";
        }

        await Kubernetes.CaptureSecretVersionsAsync(svc, config, data, ct);

        // helm rollback doesn't know the out-of-band Secret, and memory only lasts this run: keep a copy
        // in the cluster for a rollback in a later process (a resumed run after a crash or a lost lock).
        if (secret is not null)
        {
            var kubectl = Kubectl(config);
            var deployment = await kubectl.GetDeploymentJsonAsync(service, svc.Namespace, ct);
            await Kubernetes.BackUpSecretAsync(kubectl, svc.Namespace, service,
                deployment is null ? null : KubernetesDeploymentStatus.Parse(deployment).Generation, secret, data, ct);
        }

        return new ServiceSnapshot
        {
            ServiceName = service,
            Existed = true,
            Revision = release.Revision.ToString(CultureInfo.InvariantCulture),
            Data = data
        };
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var svc = await FindServiceAsync(manifest, config, service, ct);
        await RequireToolsAsync(ct, diff: true);

        if (await InstallAsync(svc, config, outputDirectory, ct) is { } error)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = error };
        }

        try
        {
            return new AppliedRevision
            {
                ServiceName = service, Success = true, Revision = await GenerationAsync(config, svc.Namespace, service, svc.Autoscaler is not null, ct)
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
        }
    }

    public Task<HealthObservation> ObserveAsync(EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
        => Kubernetes.ObserveAsync(config, service, revision, ct);

    /// <summary>
    /// Puts the secrets outside the chart back (the out-of-band Secret, Vault and Key Vault values),
    /// then <c>helm rollback</c> to the recorded revision
    /// (which also restores the ConfigMap and any inline Secret, both part of the chart). A
    /// release this rollout created is uninstalled. Returns the Deployment generation to watch.
    /// </summary>
    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        await RequireToolsAsync(ct);
        var service = snapshot.ServiceName;
        var ns = snapshot.Data.TryGetValue(NamespaceKey, out var n)
            ? n
            : KubernetesManifestGenerator.NamespaceFor(KubernetesDeploymentTarget.GetConfig(config), service);
        var helm = Helm(config);

        // A canary from this or an earlier run goes first; it isn't part of the release.
        await KubernetesTrafficShifter.RemoveCandidatesAsync(Kubectl(config), ns, service, ct);
        await Kubernetes.DeleteVaultCandidateAsync(config, KubernetesDeploymentTarget.GetConfig(config), service, ct);
        Kubernetes.TakeRestartOnPromote(ns, service);

        // The secrets outside the chart: helm rollback doesn't know them.
        // From memory in the run that captured it, otherwise from the copy Capture kept in the cluster.
        var secretsRestored = false;
        var secret = _secretBefore.TryGetValue($"{ns}/{service}", out var held)
            ? held
            : await KubernetesDeploymentTarget.ReadSecretBackupAsync(Kubectl(config), ns, snapshot, ct);
        if (secret is not null)
        {
            var kubectl = Kubectl(config);
            var before = await kubectl.GetResourceVersionAsync("secret", ns, $"{service}-secrets", ct);
            var after = await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(ns, $"{service}-secrets", secret,
                new Dictionary<string, string> { ["app"] = service }), ct);
            secretsRestored = before != after;
            _logger.LogInformation("Restored Secret {Namespace}/{Name}-secrets.", ns, service);
        }

        secretsRestored |= await Kubernetes.RestoreSecretVersionsAsync(config, KubernetesDeploymentTarget.GetConfig(config), snapshot, ct);

        // Cancelling the run kills the upgrade it was in, and the rollback comes straight after.
        var key = $"{ns}/{service}";
        int revision;
        if (snapshot.Existed)
        {
            // A release that existed goes back to its revision; uninstalling it instead would take the
            // service down. A revision that can't be read is a damaged journal, not a new release.
            if (snapshot.Revision is not { } raw ||
                !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out revision) || revision <= 0)
            {
                throw new InvalidOperationException(
                    $"The snapshot of {service} has no release revision to go back to ('{snapshot.Revision}'), so it " +
                    $"isn't rolled back. Look at 'helm history {service} --namespace {ns}' and roll it back by hand.");
            }
        }
        else
        {
            // helm uninstall takes a release in any state, a pending one included.
            await TrackAsync(key, () => helm.UninstallAsync(service, ns, ct));
            _interrupted.TryRemove(key, out _);
            _logger.LogInformation("Uninstalled new release {Namespace}/{Name}.", ns, service);
            return null;
        }

        // An inline Secret is part of the chart, so the rollback itself puts its values back. Nothing else
        // writes it in between, and Helm leaves it alone when its data is the same: a new version means
        // new values. (An out-of-band Secret was restored above, before this is read.)
        var secretName = $"{service}-secrets";
        var secretBefore = await Kubectl(config).GetResourceVersionAsync("secret", ns, secretName, ct);
        var templateBefore = await PodTemplateAsync(config, ns, service, ct);

        await RecoverInterruptedReleaseAsync(config, service, ns, ct);
        var current = await helm.StatusAsync(service, ns, ct)
                      ?? throw new InvalidOperationException($"Release {ns}/{service} no longer exists, so it can't be rolled back.");
        if (current.Revision != revision)
        {
            await TrackAsync(key, () => helm.RollbackAsync(service, ns, revision, ct));
            _logger.LogInformation("Rolled release {Namespace}/{Name} back to revision {Revision}.", ns, service, revision);
        }

        secretsRestored |= secretBefore is not null &&
                           await Kubectl(config).GetResourceVersionAsync("secret", ns, secretName, ct) != secretBefore;

        // helm rollback keeps the restartedAt annotation the apply added with kubectl, so when the two
        // revisions have the same pod template the pods stay as they are: restart them to read the
        // restored values. When the rollback changed the template, it is replacing the pods already,
        // and the new ones read the restored values (secrets are back before the Deployment changes):
        // a restart would only replace them a second time. (The ConfigMap needs neither: its hash is
        // in the pod template.)
        if (secretsRestored)
        {
            if (templateBefore is not null && await PodTemplateAsync(config, ns, service, ct) is { } templateAfter &&
                templateAfter != templateBefore)
            {
                _logger.LogInformation("The rollback of {Name} replaces its pods, which read the restored secrets.", service);
            }
            else if (await Kubectl(config).RolloutRestartAsync(service, ns, ct) is { } reason)
            {
                _logger.LogWarning("The secrets of {Name} were restored but its pods could not be restarted: {Reason}", service, reason);
            }
        }

        return await GenerationAsync(config, ns, service, snapshot.Data.ContainsKey(AutoscaledKey), ct);
    }

    /// <summary>
    /// The Deployment's pod template as the cluster returns it (<c>spec.template</c>), or null when
    /// there is no Deployment. A different template means new pods; the generation alone can't tell,
    /// since a change to the replica count bumps it too.
    /// </summary>
    private async Task<string?> PodTemplateAsync(EnvironmentConfig config, string ns, string service, CancellationToken ct)
    {
        if (await Kubectl(config).GetDeploymentJsonAsync(service, ns, ct) is not { } json)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("spec", out var spec) && spec.TryGetProperty("template", out var template)
            ? template.GetRawText()
            : "";
    }

    // ── Canary ────────────────────────────────────────────────────────────────
    // The canary Deployment is applied with kubectl next to the release and deleted after the
    // promotion, which is a normal helm upgrade. Blue-green isn't offered: helm upgrade would put
    // the Service's selector back on the release's pods while they are still being replaced.

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    public TrafficPrecision Precision => TrafficPrecision.Instances;

    public Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
        => Task.FromResult(strategy.Kind == RolloutStrategyKind.BlueGreen
            ? "helm upgrade resets the Service's selector while the release's pods are still being replaced, so the " +
              "switch wouldn't be all at once. Use Canary, or the Kubernetes target for blue-green."
            : null);

    public async Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
    {
        var svc = await FindServiceAsync(manifest, config, service, ct);
        await RequireToolsAsync(ct, diff: true);
        var kubectl = Kubectl(config);
        try
        {
            // As on Kubernetes: the candidate gets the new secrets, the release's pods keep theirs until promotion.
            await KubernetesDeploymentTarget.EnsureNamespaceIsFreeAsync(svc, kubectl, ct);
            await KubernetesTrafficShifter.RemoveCandidatesAsync(kubectl, svc.Namespace, service, ct);
            var candidateSecret = await Kubernetes.PrepareCandidateSecretsAsync(svc, config, kubectl, ct);
            return await _shifter.StartAsync(kubectl, svc, strategy, candidateSecret, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = ex.Message };
        }
    }

    public Task<HealthObservation> ObserveCandidateAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
        => KubernetesTrafficShifter.ObserveAsync(Kubectl(config), NamespaceOf(config, service), candidate, ct);

    public Task<int> ShiftTrafficAsync(EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
        => _shifter.ShiftAsync(Kubectl(config), NamespaceOf(config, service), service, candidate, percent, ct);

    /// <summary>A normal <c>helm upgrade</c> of the release; returns the Deployment generation to watch.</summary>
    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        var svc = await FindServiceAsync(manifest, config, service, ct);
        if (await InstallAsync(svc, config, outputDirectory, ct) is { } error)
        {
            throw new InvalidOperationException(error);
        }

        var kubectl = Kubectl(config);
        // The release's own secrets were written by the install above; Key Vault's already at the start.
        if (Kubernetes.TakeRestartOnPromote(svc.Namespace, service) && await kubectl.RolloutRestartAsync(service, svc.Namespace, ct) is { } reason)
        {
            _logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted: {Reason}", service, reason);
        }

        return await GenerationAsync(config, svc.Namespace, service, svc.Autoscaler is not null, ct);
    }

    public async Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        await _shifter.FinishAsync(Kubectl(config), NamespaceOf(config, service), service, ct);
        await Kubernetes.DeleteVaultCandidateAsync(config, KubernetesDeploymentTarget.GetConfig(config), service, ct);
    }

    private static string NamespaceOf(EnvironmentConfig config, string service)
        => KubernetesManifestGenerator.NamespaceFor(KubernetesDeploymentTarget.GetConfig(config), service);

    private async Task<string> GenerationAsync(EnvironmentConfig config, string ns, string service, bool autoscaled, CancellationToken ct)
    {
        var json = await Kubectl(config).GetDeploymentJsonAsync(service, ns, ct)
                   ?? throw new InvalidOperationException($"Deployment {ns}/{service} is missing after the Helm release.");
        return KubernetesDeploymentStatus.Parse(json).Revision(autoscaled);
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>The same as the Kubernetes target: the labelled namespaces under the prefix.</summary>
    public Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Kubernetes.ListManagedAsync(config, ct);

    /// <summary>
    /// Uninstalls the release, then deletes the namespace (with what the chart didn't own, such
    /// as an out-of-band Secret). Only a namespace carrying Deployify's label is touched.
    /// </summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        await RequireToolsAsync(ct);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        var ns = KubernetesManifestGenerator.NamespaceFor(cfg, service);
        if (cfg.SharedNamespace)
        {
            await DeleteFromSharedNamespaceAsync(config, cfg, service, options, ct);
            return;
        }

        var managed = await Kubectl(config).GetOwnedNamespacesAsync(cfg.NamespacePrefix, ct);
        if (!managed.Contains(ns, StringComparer.OrdinalIgnoreCase))
        {
            _logger.LogInformation("Namespace {Namespace} is not there (or not Deployify's); nothing to delete.", ns);
            return;
        }

        await Helm(config).UninstallAsync(service, ns, ct);
        _logger.LogInformation("Uninstalled release {Namespace}/{Name}.", ns, service);
        await Kubernetes.DeleteServiceAsync(config, service, options, ct);
    }

    /// <summary>
    /// In a shared namespace: uninstalls the release when it is the environment's (one of its objects has
    /// the environment's label), then deletes what is left of the service as the Kubernetes target does,
    /// the Secrets Deployify wrote beside the release and, with --volumes, the volumes Helm keeps.
    /// </summary>
    private async Task DeleteFromSharedNamespaceAsync(
        EnvironmentConfig config, KubernetesTargetConfig cfg, string service, DeleteOptions options, CancellationToken ct)
    {
        var ns = cfg.Namespace!.Trim();
        var (services, _) = await KubernetesSharedNamespace.FindAsync(Kubectl(config), cfg, ct);
        if (services.Contains(service) && await Helm(config).StatusAsync(service, ns, ct) is not null)
        {
            await Helm(config).UninstallAsync(service, ns, ct);
            _logger.LogInformation("Uninstalled release {Namespace}/{Name}.", ns, service);
        }

        await Kubernetes.DeleteServiceAsync(config, service, options, ct);
    }

    /// <summary>As on Kubernetes: with --volumes, the namespaces that only held a removed service's volumes.</summary>
    public Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Kubernetes.DestroyEnvironmentAsync(config, options, ct);

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Kubernetes.DescribeKeptAsync(config, options, ct);
}
