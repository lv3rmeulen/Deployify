using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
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

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var gitops = RequireRepo(config);
        var git = Git(config);
        await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
        var head = await git.HeadAsync(ct);
        var existed = head is not null && Directory.Exists(Path.Combine(EnvironmentDirectory(git, RepoPath(config)), service));

        var snapshot = new ServiceSnapshot { ServiceName = service, Existed = existed, Revision = existed ? head : null };
        if (head is not null)
        {
            snapshot.Data[CommitData] = head;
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
            var secretsChanged = await Kubernetes.SyncSecretsAsync(svc, config, kubectl, ct);

            var git = Git(config);
            await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
            var environment = EnvironmentDirectory(git, repoPath);
            await GitOpsTree.CopyIntoAsync(tree, environment, [service], ct);

            var created = await git.CommitAsync(repoPath, CommitMessage(config, "update", [service]), gitops.AuthorName, gitops.AuthorEmail, ct);
            if (created is not null)
            {
                await git.PushAsync(gitops.Branch, ct);
                Logger.LogInformation("[git] Pushed {Commit} ({Service}) to {Branch}.", ArgoCdManifests.Short(created), service, gitops.Branch);
            }

            var commit = created ?? await git.HeadAsync(ct) ?? throw new InvalidOperationException("The branch has no commit.");
            if (gitops.Register)
            {
                await RegisterAsync(config, environment, [svc], ct);
            }

            await RefreshAsync(Controller(config), config, [RegistrationName(config, service)], ct);

            // The controller can't see a change to an out-of-band Secret: restart the pods that read it.
            if (secretsChanged && !await kubectl.RolloutRestartAsync(svc.ServiceName, svc.Namespace, ct))
            {
                Logger.LogWarning("Secrets of {Name} changed but its pods could not be restarted (is it deployed yet?).", service);
            }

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
        var commit = revision;
        if (ControllerRevision(json) is { } seen && !ArgoCdManifests.SameCommit(seen, revision) &&
            await Git(config).IsAncestorAsync(revision, seen, ct))
        {
            commit = seen;
        }

        var observation = Evaluate(json, commit);
        return observation with { Detail = observation.Detail is null ? null : $"{ControllerName}: {observation.Detail}" };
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

        var gitops = RequireRepo(config);
        var repoPath = RepoPath(config);
        var git = Git(config);
        await git.SyncAsync(gitops.RepoUrl, gitops.Branch, ct);
        await git.RestorePathsAsync(before,
            [$"{repoPath}/{snapshot.ServiceName}", $"{repoPath}/{GitOpsTree.RegistrationFolder}/{snapshot.ServiceName}.yaml"], ct);

        var created = await git.CommitAsync(repoPath, CommitMessage(config, "roll back", [snapshot.ServiceName]),
            gitops.AuthorName, gitops.AuthorEmail, ct);
        if (created is null)
        {
            return await git.HeadAsync(ct); // already as it was
        }

        await git.PushAsync(gitops.Branch, ct);
        Logger.LogInformation("[git] Pushed {Commit}: {Service} back as it was at {Before}.",
            ArgoCdManifests.Short(created), snapshot.ServiceName, ArgoCdManifests.Short(before));

        var registration = GitOpsTree.RegistrationFile(EnvironmentDirectory(git, repoPath), snapshot.ServiceName);
        if (gitops.Register && File.Exists(registration))
        {
            await Controller(config).ApplyFileAsync(registration, ct);
        }

        await RefreshAsync(Controller(config), config, [RegistrationName(config, snapshot.ServiceName)], ct);
        return created;
    }

    /// <summary>False: the controller applies whatever the branch says; undoing a commit is Deployify's job.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// A rollout watches the controller, so the commits must be pushed and kubectl must be able to
    /// read the controller's objects.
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

        return await MissingToolsAsync(config, needKubectl: true, ct);
    }

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
