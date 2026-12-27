using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.GitOps;

/// <summary>
/// Health-gated rollouts: one service at a time, each its own commit, pushed and then watched
/// through the controller's status until it has taken up that commit (or a later one) and reports
/// the service healthy. To undo a service, its folder and registration go back to what they were
/// in the commit the rollout started from, in a new commit; a service that didn't exist is removed
/// the way prune removes it. History is never rewritten.
/// </summary>
public abstract partial class GitOpsDeploymentTarget : IRolloutTarget
{
    /// <summary>Snapshot data: the branch's commit when the rollout started.</summary>
    private const string CommitData = "commit";
    private const string NamespaceData = "namespace";

    /// <summary>
    /// The values of each service's out-of-band Secret when the rollout captured it, by
    /// <c>namespace/service</c>, for a rollback in the same run. A rollback in a later run reads the copy
    /// Capture keeps in the cluster instead, as on the Kubernetes and Helm targets.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, SensitiveValue>> _secretBefore = new();

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var gitops = RequireRepo(config);
        var git = Git(config);
        string? head;
        bool existed;
        await using (await git.LockAsync(ct))
        {
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
            head = await git.HeadAsync(ct);
            existed = head is not null && Directory.Exists(Path.Combine(EnvironmentDirectory(git, RepoPath(config)), service));
        }

        var snapshot = new ServiceSnapshot { ServiceName = service, Existed = existed, Revision = existed ? head : null };
        if (head is not null)
        {
            snapshot.Data[CommitData] = head;
        }

        // Secrets aren't in the repository (they are applied with kubectl or kept in Vault or Key Vault),
        // so reverting the commit wouldn't put them back: keep their values, or versions, to restore them.
        var svc = existed ? (await GenerateServicesAsync(manifest, config, ct)).FirstOrDefault(s => s.ServiceName == service) : null;
        if (svc is { UsesVaultAgent: true } or { UsesKeyVaultCsi: true })
        {
            snapshot.Data[NamespaceData] = svc.Namespace;
            await Kubernetes.CaptureSecretVersionsAsync(svc, config, snapshot.Data, ct);
        }

        if (svc is { UsesSecretRefs: true, UsesKeyVaultCsi: false })
        {
            snapshot.Data[NamespaceData] = svc.Namespace;
            try
            {
                var kubectl = Kubectl(config);
                if (await kubectl.GetSecretDataAsync(svc.Namespace, KubernetesManifestGenerator.SecretName(svc), ct) is { } secret)
                {
                    _secretBefore[$"{svc.Namespace}/{service}"] = secret;

                    // Memory only lasts this run: keep a copy in the cluster (its name goes in the journal,
                    // never a value) for a rollback in a later run, as the Kubernetes and Helm targets do.
                    var deployment = await kubectl.GetDeploymentJsonAsync(service, svc.Namespace, ct);
                    await Kubernetes.BackUpSecretAsync(kubectl, svc.Namespace, service,
                        deployment is null ? null : KubernetesDeploymentStatus.Parse(deployment).Generation, secret, snapshot.Data, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarning("Could not read the Secret of {Name} ({Message}); a rollback will not restore it.", service, ex.Message);
            }
        }

        return snapshot;
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var services = await GenerateServicesAsync(manifest, config, ct);
        if (services.FirstOrDefault(s => s.ServiceName == service) is not { } svc)
        {
            return Failed(service, $"{service} isn't deployed by {DisplayName}.");
        }

        var tree = GitOpsTree.TreeDirectory(outputDirectory);
        if (!Directory.Exists(Path.Combine(tree, service)))
        {
            return Failed(service, $"Generated files for {service} not found in {tree}. Run 'deployify plan' first.");
        }

        var gitops = GetGitOpsConfig(config);
        try
        {
            var repoPath = RepoPath(config);
            var kubectl = Kubectl(config);
            var marker = await ProgressiveMarkerAsync(config, service, ct); // before the Secret, which Flagger watches too
            await ClaimSharedNamespaceAsync(config, [svc], kubectl, ct);
            var secretsChanged = await Kubernetes.SyncSecretsAsync(svc, config, kubectl, ct);

            var git = Git(config);
            string commit;
            await using (await git.LockAsync(ct))
            {
                await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
                var environment = EnvironmentDirectory(git, repoPath);
                GitOpsTree.CheckPlacement(git.CheckoutDirectory, environment);
                CheckOwner(config, environment, repoPath);
                await StampSecretsUpdatedAsync([svc], secretsChanged ? new HashSet<string>(StringComparer.Ordinal) { service } : new HashSet<string>(),
                    config, tree, environment, ct);
                var changed = GitOpsTree.Compare(tree, environment, service);
                await GitOpsTree.CopyIntoAsync(tree, environment, [service], ct);
                await GitOpsTree.ClaimAsync(environment, EnvironmentName(config), ct);

                var created = await git.CommitAsync(repoPath, CommitMessage(config, "update", [service]), gitops.AuthorName, gitops.AuthorEmail, ct);
                if (created is not null)
                {
                    await git.PushAsync(gitops.Branch, ct);
                    Logger.LogInformation("[git] Pushed {Commit} ({Service}) to {Branch}.", ArgoCdManifests.Short(created), service, gitops.Branch);
                }

                commit = created ?? await git.HeadAsync(ct) ?? throw new InvalidOperationException("The branch has no commit.");
                Expect(config, service, commit, marker, (created is not null && ChangesWorkload(changed)) || secretsChanged);
                if (gitops.Register)
                {
                    await RegisterAsync(config, environment, [svc], ct);
                }
            }

            await RefreshAsync(Controller(config), config, [RegistrationName(config, service)], ct);

            return new AppliedRevision { ServiceName = service, Success = true, Revision = commit };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(service, ex.Message);
        }
    }

    /// <summary>
    /// Asks the controller about the service. The branch moves on while a rollout runs (the next
    /// service is a commit of its own), so a controller that took up a later commit has taken up
    /// this one too, and is judged at the commit it is on.
    /// </summary>
    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var json = await Controller(config).GetJsonAsync(
            RegistrationResource, RegistrationNamespace(config), RegistrationName(config, service), ct);
        var at = await CommitToJudgeAsync(config, json, revision, later: null, ct);
        var observation = Evaluate(json, at);
        observation = observation with { Detail = observation.Detail is null ? null : $"{ControllerName}: {observation.Detail}" };
        observation = await WithNewPodsAsync(config, service, json, at, observation, ct);
        return await WithProgressiveAsync(config, service, revision, observation, ct);
    }

    /// <summary>
    /// The commit to judge a service's object at: <paramref name="commit"/>, or the later commit the
    /// controller has taken up instead. Both controllers follow the branch, which other commits move
    /// on while Deployify waits: the next service of a rollout, another environment in the same
    /// repository, a person. One that is at a commit after <paramref name="commit"/> has applied it
    /// too. <paramref name="later"/>, when given, remembers commits found to come after it, so a
    /// wait that polls doesn't ask git each time.
    /// </summary>
    private async Task<string> CommitToJudgeAsync(
        EnvironmentConfig config, string? json, string commit, ConcurrentDictionary<string, bool>? later, CancellationToken ct)
    {
        if (ControllerRevision(json) is not { } seen || ArgoCdManifests.SameCommit(seen, commit))
        {
            return commit;
        }

        if (later is not null && later.ContainsKey(seen))
        {
            return seen;
        }

        // Not remembered when false: a fetch that failed this time may work the next.
        if (!await IsAncestorAsync(Git(config), commit, seen, ct))
        {
            return commit;
        }

        later?.TryAdd(seen, true);
        return seen;
    }

    /// <summary>Asks the clone, which may fetch, so it takes the clone's lock.</summary>
    private static async Task<bool> IsAncestorAsync(GitRunner git, string ancestor, string commit, CancellationToken ct)
    {
        await using var clone = await git.LockAsync(ct);
        return await git.IsAncestorAsync(ancestor, commit, ct);
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        if (!snapshot.Existed)
        {
            // A new service: remove it as prune would, controller object first.
            await DeleteServiceAsync(config, snapshot.ServiceName, new DeleteOptions(), ct);
            return null;
        }

        if (!snapshot.Data.TryGetValue(CommitData, out var before))
        {
            return null;
        }

        var marker = await ProgressiveMarkerAsync(config, snapshot.ServiceName, ct);

        // Secrets first, so the pods the restored commit rolls read the restored values. When that fails, the
        // repository is still put back: the manifests must not stay at the version being rolled back either.
        var secretRestored = false;
        var secretFailures = new List<string>();
        try
        {
            secretRestored = await RestoreSecretAsync(config, snapshot, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            secretFailures.Add(ex.Message);
        }

        try
        {
            secretRestored |= await Kubernetes.RestoreSecretVersionsAsync(config, KubernetesDeploymentTarget.GetConfig(config), snapshot, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            secretFailures.Add(ex.Message);
        }

        var restored = await RestoreRepositoryAsync(config, snapshot, before, marker, secretRestored, ct);
        if (secretFailures.Count > 0)
        {
            throw new InvalidOperationException(
                $"{snapshot.ServiceName} is back as it was in the repository ({ArgoCdManifests.Short(restored)}), but its secrets " +
                $"couldn't be put back: {string.Join("; ", secretFailures)}. Its pods may run that version with the values " +
                "of the one rolled back: put the secrets back, or deploy again.");
        }

        return restored;
    }

    /// <summary>
    /// Puts the service's folder and registration back as they were at <paramref name="before"/>, in a new
    /// commit, and returns the commit to wait for.
    /// </summary>
    private async Task<string?> RestoreRepositoryAsync(
        EnvironmentConfig config, ServiceSnapshot snapshot, string before, (bool Watch, string? Marker) marker, bool secretRestored,
        CancellationToken ct)
    {
        var gitops = RequireRepo(config);
        var repoPath = RepoPath(config);
        var git = Git(config);
        string? created;
        // Restored secrets reach the pods when the controller rolls them, which it does when the restored
        // commit changes their secrets stamp; otherwise they are restarted here.
        var restart = secretRestored;
        await using (await git.LockAsync(ct))
        {
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
            CheckOwner(config, EnvironmentDirectory(git, repoPath), repoPath);
            var folder = Path.Combine(EnvironmentDirectory(git, repoPath), snapshot.ServiceName);
            var workloadBefore = WorkloadFiles(folder);
            var stampBefore = GitOpsTree.SecretsUpdated(folder);
            await git.RestorePathsAsync(before,
                [$"{repoPath}/{snapshot.ServiceName}", $"{repoPath}/{GitOpsTree.RegistrationFolder}/{snapshot.ServiceName}.yaml"], ct);
            var workloadChanged = WorkloadFiles(folder) != workloadBefore;

            created = await git.CommitAsync(repoPath, CommitMessage(config, "roll back", [snapshot.ServiceName]),
                gitops.AuthorName, gitops.AuthorEmail, ct);
            if (created is null)
            {
                var head = await git.HeadAsync(ct); // already as it was
                if (head is not null)
                {
                    Expect(config, snapshot.ServiceName, head, marker, secretRestored);
                }

                await RestartForSecretAsync(config, snapshot, secretRestored, ct);
                return head;
            }

            Expect(config, snapshot.ServiceName, created, marker, workloadChanged || secretRestored);
            restart = secretRestored && GitOpsTree.SecretsUpdated(folder) == stampBefore;

            await git.PushAsync(gitops.Branch, ct);
            Logger.LogInformation("[git] Pushed {Commit}: {Service} back as it was at {Before}.",
                ArgoCdManifests.Short(created), snapshot.ServiceName, ArgoCdManifests.Short(before));

            var registration = GitOpsTree.RegistrationFile(EnvironmentDirectory(git, repoPath), snapshot.ServiceName);
            if (gitops.Register && File.Exists(registration))
            {
                await Controller(config).ApplyFileAsync(registration, ct);
            }
        }

        await RefreshAsync(Controller(config), config, [RegistrationName(config, snapshot.ServiceName)], ct);
        await RestartForSecretAsync(config, snapshot, restart, ct);
        return created;
    }

    /// <summary>The service's Deployment and ConfigMap as text, to tell whether a restore changed what Flagger analyses.</summary>
    private static string WorkloadFiles(string folder)
        => string.Concat(new[] { "deployment.yaml", "configmap.yaml" }
            .Select(f => Path.Combine(folder, f))
            .Select(f => File.Exists(f) ? File.ReadAllText(f).ReplaceLineEndings("\n") : "\0"));

    /// <summary>
    /// Puts the service's Secret back as captured: from memory in the run that captured it, otherwise from
    /// the copy kept in the cluster (throws when that copy is gone). True when that changed it.
    /// </summary>
    private async Task<bool> RestoreSecretAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Data.TryGetValue(NamespaceData, out var ns))
        {
            return false;
        }

        var kubectl = Kubectl(config);
        var secret = _secretBefore.TryGetValue($"{ns}/{snapshot.ServiceName}", out var held)
            ? held
            : await KubernetesDeploymentTarget.ReadSecretBackupAsync(kubectl, ns, snapshot, ct);
        if (secret is null)
        {
            return false;
        }

        var name = $"{snapshot.ServiceName}-secrets";
        var before = await kubectl.GetResourceVersionAsync("secret", ns, name, ct);
        var after = await kubectl.ServerSideApplyAsync(KubernetesSecretManifest.Build(ns, name, secret,
            new Dictionary<string, string> { ["app"] = snapshot.ServiceName }), ct);
        Logger.LogInformation("Restored Secret {Namespace}/{Name}.", ns, name);
        return before != after;
    }

    /// <summary>
    /// The controller can't see a change to secrets kept outside the repository: restart the pods that
    /// read them, when the restored commit doesn't make the controller roll them.
    /// </summary>
    private async Task RestartForSecretAsync(EnvironmentConfig config, ServiceSnapshot snapshot, bool secretRestored, CancellationToken ct)
    {
        if (secretRestored && snapshot.Data.TryGetValue(NamespaceData, out var ns) &&
            await Kubectl(config).RolloutRestartAsync(snapshot.ServiceName, ns, ct) is { } reason)
        {
            Logger.LogWarning("The Secret of {Name} was restored but its pods could not be restarted: {Reason}", snapshot.ServiceName, reason);
        }
    }

    /// <summary>False: the controller applies whatever the branch says; undoing a commit is Deployify's job.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// A rollout watches the controller, so the commits must be pushed, the controller must take
    /// them up on its own, and kubectl must be able to read the controller's objects.
    /// </summary>
    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var gitops = GetGitOpsConfig(config);
        if (string.IsNullOrWhiteSpace(gitops.RepoUrl))
        {
            return "targetConfig.gitops.repoUrl is not set";
        }

        if (!gitops.Push)
        {
            return $"targetConfig.gitops.push is off, so {ControllerName} never sees the commits";
        }

        if (ControllerWontSyncReason(config) is { } reason)
        {
            return reason;
        }

        return await MissingToolsAsync(config, needKubectl: true, ct);
    }

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
