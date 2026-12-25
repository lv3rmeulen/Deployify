using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.GitOps;

/// <summary>
/// GitOps with Flux: one GitRepository for the environment and a Kustomization per service,
/// named like its namespace, in targetConfig["flux"].namespace. <c>gitops.wait</c> watches the
/// Kustomization's last applied revision and Ready condition.
/// </summary>
public sealed class FluxDeploymentTarget : GitOpsDeploymentTarget
{
    public FluxDeploymentTarget(IPublisher publisher, ILoggerFactory loggers)
        : this(publisher, loggers, ProcessRunner.Default)
    {
    }

    internal FluxDeploymentTarget(IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes)
        : base(publisher, loggers, processes)
    {
    }

    public override DeploymentTargetType TargetType => DeploymentTargetType.Flux;

    public override string DisplayName => "Flux (GitOps)";

    protected override string ControllerName => "Flux";

    protected override string ControllerCrd => FluxManifests.Crd;

    protected override string RegistrationResource => FluxManifests.KustomizationResource;

    protected override string RegistrationKind => "Kustomization";

    internal static FluxTargetConfig GetFluxConfig(EnvironmentConfig config) => Read<FluxTargetConfig>(config, "flux");

    protected override string RegistrationNamespace(EnvironmentConfig config) => GetFluxConfig(config).Namespace;

    protected override IEnumerable<string> SettingsProblems(EnvironmentConfig config)
    {
        var flux = GetFluxConfig(config);
        if (KubernetesNames.NamespaceProblem("targetConfig.flux.namespace", flux.Namespace) is { } ns)
        {
            yield return ns;
        }

        // The GitRepository's name: the setting, or else the namespace prefix.
        var source = FluxManifests.SourceName(flux, KubernetesConfig(config));
        if (KubernetesNames.NameProblem(
                string.IsNullOrWhiteSpace(flux.SourceName) ? "targetConfig.flux.sourceName (the kubernetes.namespacePrefix)" : "targetConfig.flux.sourceName",
                source) is { } name)
        {
            yield return name;
        }

        if (!string.IsNullOrWhiteSpace(flux.SecretRef) && KubernetesNames.NameProblem("targetConfig.flux.secretRef", flux.SecretRef) is { } secret)
        {
            yield return secret;
        }
    }

    protected override string RenderServiceRegistration(KubernetesServiceManifest svc, EnvironmentConfig config, string repoPath)
        => FluxManifests.Kustomization(svc, GetFluxConfig(config), KubernetesConfig(config), repoPath);

    /// <summary>The GitRepository, unless an existing one is used (<c>flux.createSource</c> off).</summary>
    protected override string? RenderEnvironmentRegistration(EnvironmentConfig config)
    {
        var flux = GetFluxConfig(config);
        return flux.CreateSource ? FluxManifests.GitRepository(GetGitOpsConfig(config), flux, KubernetesConfig(config)) : null;
    }

    protected override HealthObservation Evaluate(string? json, string commit) => FluxManifests.Evaluate(json, commit);

    protected override string? ControllerRevision(string? json) => FluxManifests.Revision(json);

    protected override bool HasApplied(string? json, string commit) => FluxManifests.Applied(json, commit);

    /// <summary>
    /// <c>flux.timeout</c>: how long the Kustomization waits for its objects (<c>wait: true</c>) before it
    /// reports HealthCheckFailed.
    /// </summary>
    protected override TimeSpan? ControllerTimeout(EnvironmentConfig config)
        => Durations.TryParse(GetFluxConfig(config).Timeout, out var timeout) && timeout > TimeSpan.Zero ? timeout : null;

    /// <summary>
    /// A Kustomization with prune off leaves everything it applied in the cluster when it is
    /// deleted, so destroy and prune would report a service removed that is still running.
    /// </summary>
    protected override bool DeletingMayLeaveItRunning => true;

    protected override string? WhyDeletingLeavesItRunning(string registrationJson)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(registrationJson);
        if (!doc.RootElement.TryGetProperty("spec", out var spec) ||
            !spec.TryGetProperty("prune", out var prune) || prune.ValueKind != System.Text.Json.JsonValueKind.False)
        {
            return null;
        }

        var name = doc.RootElement.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("name", out var n)
            ? n.GetString()
            : null;
        return $"its Kustomization {name} has prune off, so deleting it would leave everything it applied running. " +
               "Set targetConfig.flux.prune to true and apply, then remove the service again, or delete its objects yourself.";
    }

    // ── Flagger's verdict, which the Kustomization's health doesn't include ────

    private protected override async Task<(bool Watch, string? Marker)> ProgressiveMarkerAsync(
        EnvironmentConfig config, string service, CancellationToken ct)
    {
        if (!RolloutStrategies.For(config, service).IsProgressive)
        {
            return (false, null);
        }

        try
        {
            return (true, FlaggerStatus.AppliedSpec(
                await Controller(config).GetJsonAsync(FlaggerStatus.Resource, RegistrationName(config, service), service, ct)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without it the gate can't tell a stale result from the new one; it still waits for Flagger to finish.
            Logger.LogWarning("Could not read the Flagger Canary of {Name} ({Message}).", service, ex.Message);
            return (true, null);
        }
    }

    private protected override async Task<HealthObservation?> ProgressiveStatusAsync(
        EnvironmentConfig config, string service, FlaggerExpectation? expected, CancellationToken ct)
    {
        if (!RolloutStrategies.For(config, service).IsProgressive)
        {
            return null;
        }

        try
        {
            var json = await Controller(config).GetJsonAsync(FlaggerStatus.Resource, RegistrationName(config, service), service, ct);
            return FlaggerStatus.Evaluate(json, expected, DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthObservation.Progressing($"could not read the Flagger Canary: {ex.Message}");
        }
    }

    /// <summary>Flagger looks for a new version once per analysis interval: allow two, and some slack.</summary>
    private protected override TimeSpan ProgressiveGrace(EnvironmentConfig config, string service)
    {
        var strategy = RolloutStrategies.For(config, service);
        var interval = strategy.Kind == RolloutStrategyKind.Canary && strategy.Steps.Count > 0
            ? strategy.Steps[0].Pause
            : Durations.TryParse(GetFluxConfig(config).Flagger.Interval, out var i) ? i : TimeSpan.FromMinutes(1);
        return interval * 2 + TimeSpan.FromSeconds(30);
    }

    /// <summary>Flagger, which must be installed in the cluster.</summary>
    protected override string? StrategyUnsupportedReason(KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config)
        => ProgressiveDelivery.FlaggerUnsupportedReason(svc, strategy, GetFluxConfig(config).Flagger);

    protected override IReadOnlyList<(string FileName, string Content)> WithStrategy(
        KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config,
        IReadOnlyList<(string FileName, string Content)> files)
        => ProgressiveDelivery.Flagger(svc, strategy, GetFluxConfig(config).Flagger, files);

    /// <summary>Asks source-controller to fetch the new commit, then each Kustomization to apply it.</summary>
    protected override async Task RefreshAsync(
        ControllerClient client, EnvironmentConfig config, IReadOnlyList<string> registrationNames, CancellationToken ct)
    {
        var flux = GetFluxConfig(config);
        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var source = FluxManifests.SourceName(flux, KubernetesConfig(config));
        if (!await client.AnnotateAsync(FluxManifests.GitRepositoryResource, flux.Namespace, source, FluxManifests.ReconcileAnnotation, now, ct))
        {
            Logger.LogDebug("Could not ask Flux to fetch {Source}; it will see the commit within {Interval}.", source, flux.Interval);
        }

        foreach (var name in registrationNames)
        {
            if (!await client.AnnotateAsync(FluxManifests.KustomizationResource, flux.Namespace, name, FluxManifests.ReconcileAnnotation, now, ct))
            {
                Logger.LogDebug("Could not ask Flux to reconcile {Name}.", name);
            }
        }
    }
}
