using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.GitOps;

/// <summary>
/// GitOps with Argo CD: each service's folder is an Argo CD Application named like its
/// namespace, in targetConfig["argocd"].namespace. Argo CD syncs it (automatically by default)
/// and reports sync and health status, which <c>gitops.wait</c> watches.
/// </summary>
public sealed class ArgoCdDeploymentTarget : GitOpsDeploymentTarget
{
    public ArgoCdDeploymentTarget(IPublisher publisher, ILoggerFactory loggers)
        : this(publisher, loggers, ProcessRunner.Default)
    {
    }

    internal ArgoCdDeploymentTarget(IPublisher publisher, ILoggerFactory loggers, IProcessRunner processes)
        : base(publisher, loggers, processes)
    {
    }

    public override DeploymentTargetType TargetType => DeploymentTargetType.ArgoCd;

    public override string DisplayName => "Argo CD (GitOps)";

    protected override string ControllerName => "Argo CD";

    protected override string ControllerCrd => ArgoCdManifests.Crd;

    protected override string RegistrationResource => ArgoCdManifests.Resource;

    protected override string RegistrationKind => "Application";

    internal static ArgoCdTargetConfig GetArgoCdConfig(EnvironmentConfig config) => Read<ArgoCdTargetConfig>(config, "argocd");

    protected override string RegistrationNamespace(EnvironmentConfig config) => GetArgoCdConfig(config).Namespace;

    protected override IEnumerable<string> SettingsProblems(EnvironmentConfig config)
    {
        if (KubernetesNames.NamespaceProblem("targetConfig.argocd.namespace", GetArgoCdConfig(config).Namespace) is { } problem)
        {
            yield return problem;
        }
    }

    protected override string RenderServiceRegistration(KubernetesServiceManifest svc, EnvironmentConfig config, string repoPath)
        => ArgoCdManifests.Application(svc, RegistrationName(config, svc.ServiceName), GetGitOpsConfig(config), GetArgoCdConfig(config), repoPath,
            RolloutStrategies.For(config, svc.ServiceName));

    /// <summary>Argo Rollouts, which must be installed in the cluster.</summary>
    protected override string? StrategyUnsupportedReason(KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config)
        => ProgressiveDelivery.ArgoRolloutsUnsupportedReason(svc, strategy);

    protected override IReadOnlyList<(string FileName, string Content)> WithStrategy(
        KubernetesServiceManifest svc, RolloutStrategy strategy, EnvironmentConfig config,
        IReadOnlyList<(string FileName, string Content)> files)
        => ProgressiveDelivery.ArgoRollouts(svc, strategy, files);

    /// <summary>
    /// Without <c>autoSync</c>, Argo CD only notices a commit (OutOfSync) until someone syncs it,
    /// so a health gate waiting for it would run out of time and roll back every time.
    /// </summary>
    protected override string? ControllerWontSyncReason(EnvironmentConfig config)
        => GetArgoCdConfig(config).AutoSync
            ? null
            : "targetConfig.argocd.autoSync is off, so Argo CD doesn't sync the commits until someone syncs them";

    /// <summary>Argo CD reads the repository itself (with credentials configured in Argo CD); nothing is shared.</summary>
    protected override string? RenderEnvironmentRegistration(EnvironmentConfig config) => null;

    protected override HealthObservation Evaluate(string? json, string commit) => ArgoCdManifests.Evaluate(json, commit);

    protected override string? ControllerRevision(string? json) => ArgoCdManifests.Revision(json);

    protected override bool HasApplied(string? json, string commit) => ArgoCdManifests.Applied(json, commit);

    protected override async Task RefreshAsync(
        ControllerClient client, EnvironmentConfig config, IReadOnlyList<string> registrationNames, CancellationToken ct)
    {
        var ns = RegistrationNamespace(config);
        foreach (var name in registrationNames)
        {
            if (!await client.AnnotateAsync(ArgoCdManifests.Resource, ns, name, ArgoCdManifests.RefreshAnnotation, "normal", ct))
            {
                Logger.LogDebug("Could not ask Argo CD to refresh {Name}; it will see the commit at its next poll.", name);
            }
        }
    }
}
