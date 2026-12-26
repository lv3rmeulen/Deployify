using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// Health-gated rollouts through Argo CD, against a real git repository (a bare one in a temp
/// folder) with kubectl faked: a commit per service, the controller's status read at that commit
/// or a later one, and a rollback that is a new commit putting the folder back.
/// </summary>
public sealed class GitOpsRolloutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _dir = new();
    private readonly FakeProcessRunner _kubectl = new();

    /// <summary>The commit Argo CD reports each Application synced to; healthy unless listed in <see cref="_degraded"/>.</summary>
    private readonly Dictionary<string, string> _synced = new(StringComparer.Ordinal);

    private readonly HashSet<string> _degraded = new(StringComparer.Ordinal);

    public GitOpsRolloutTests()
    {
        Git(_dir.Path, "init", "--quiet", "--bare", "--initial-branch=main", Remote);
        _kubectl
            .When(s => s.Args.Contains("crd"), s => new ProcessResult(0, "customresourcedefinition/" + s.Args[s.Args.ToList().IndexOf("crd") + 1], ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o") && !s.Args.Contains("crd"), s =>
            {
                var name = _synced.Keys.FirstOrDefault(s.Args.Contains);
                // As kubectl: with --ignore-not-found a missing object is empty output, not an error.
                return name is null
                    ? s.Args.Contains("--ignore-not-found") ? new ProcessResult(0, "", "") : new ProcessResult(1, "", "NotFound")
                    : new ProcessResult(0, Application(_synced[name], _degraded.Contains(name) ? "Degraded" : "Healthy"), "");
            });
    }

    public void Dispose() => _dir.Dispose();

    private string Remote => _dir.File("remote.git");

    private string Checkout => _dir.File("checkout");

    private ArgoCdDeploymentTarget Target() => new(NSubstitute.Substitute.For<IPublisher>(),
        Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new GitAndFakeKubectl(_kubectl))
    {
        PollInterval = TimeSpan.Zero
    };

    private EnvironmentConfig Config(string tag = "v1.0.0", bool push = true)
    {
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, Checkout,
            gitops: new { repoUrl = Remote, checkoutDirectory = Checkout, push, authorName = "test", authorEmail = "test@example.com" });
        config.ImageTag = tag;
        return config;
    }

    /// <summary>What the remote's main branch has for <paramref name="path"/>.</summary>
    private string RemoteFile(string path) => Git(_dir.Path, "--git-dir", Remote, "show", $"main:{path}");

    private string RemoteHead => Git(_dir.Path, "--git-dir", Remote, "rev-parse", "main").Trim();

    private async Task<AppliedRevision> ApplyServiceAsync(ArgoCdDeploymentTarget target, EnvironmentConfig config, string service)
    {
        await target.GenerateAsync(Fixtures.Manifest(), config, _dir.Path, Ct);
        return await target.ApplyServiceAsync(Fixtures.Manifest(), config, _dir.Path, service, Ct);
    }

    [Fact]
    public async Task EachService_IsACommitOfItsOwn_Pushed_AndRegistered()
    {
        var target = Target();
        var config = Config();

        var api = await ApplyServiceAsync(target, config, "api");
        var worker = await ApplyServiceAsync(target, config, "worker");

        api.Success.ShouldBeTrue(api.Error);
        worker.Success.ShouldBeTrue(worker.Error);
        worker.Revision.ShouldBe(RemoteHead);
        api.Revision.ShouldNotBe(worker.Revision);
        RemoteFile("deployify/test/api/deployment.yaml").ShouldContain("v1.0.0");
        _kubectl.Calls.Where(c => c.Args.Contains("apply")).Select(c => Path.GetFileName(c.Args[^1])).ShouldBe(["api.yaml", "worker.yaml"]);
    }

    [Fact]
    public async Task Observe_IsHealthy_OnceArgoCdSyncedTheCommit()
    {
        var target = Target();
        var config = Config();
        var api = await ApplyServiceAsync(target, config, "api");

        _synced["test-api"] = "0000000000000000000000000000000000000000";
        (await target.ObserveAsync(config, "api", api.Revision!, Ct)).State.ShouldBe(HealthState.Progressing);

        _synced["test-api"] = api.Revision!;
        (await target.ObserveAsync(config, "api", api.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Fact]
    public async Task Observe_AcceptsALaterCommit_TheNextServiceMade()
    {
        var target = Target();
        var config = Config();
        var api = await ApplyServiceAsync(target, config, "api");
        var worker = await ApplyServiceAsync(target, config, "worker");

        // Argo CD tracks the branch, which is at the worker's commit by now.
        _synced["test-api"] = worker.Revision!;
        var observed = await target.ObserveAsync(config, "api", api.Revision!, Ct);

        observed.State.ShouldBe(HealthState.Healthy);
        _degraded.Add("test-api");
        (await target.ObserveAsync(config, "api", api.Revision!, Ct)).State.ShouldBe(HealthState.Failed);
    }

    [Fact]
    public async Task Restore_IsANewCommit_PuttingTheFolderBack()
    {
        var target = Target();
        await ApplyServiceAsync(target, Config("v1.0.0"), "api");
        var snapshot = await target.CaptureAsync(Fixtures.Manifest(), Config("v2.0.0"), "api", Ct);
        await ApplyServiceAsync(target, Config("v2.0.0"), "api");
        RemoteFile("deployify/test/api/deployment.yaml").ShouldContain("v2.0.0");
        var history = Git(_dir.Path, "--git-dir", Remote, "rev-list", "--count", "main").Trim();

        var restored = await target.RestoreAsync(Config("v2.0.0"), snapshot, Ct);

        snapshot.Existed.ShouldBeTrue();
        restored.ShouldBe(RemoteHead);
        RemoteFile("deployify/test/api/deployment.yaml").ShouldContain("v1.0.0");
        int.Parse(Git(_dir.Path, "--git-dir", Remote, "rev-list", "--count", "main").Trim())
            .ShouldBe(int.Parse(history) + 1); // a new commit, history kept
    }

    [Fact]
    public async Task Restore_PutsTheSecretBack_AndTheCommitRollsThePods()
    {
        // The Secret lives in the cluster, not in the repository: the cluster below keeps it.
        string? secretJson = null;
        var version = 0;
        _kubectl
            .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains("pg-secrets") == true && s.Stdin.Contains("Secret"), s =>
            {
                if (s.Stdin != secretJson)
                {
                    secretJson = s.Stdin;
                    version++;
                }

                return new ProcessResult(0, version.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
            })
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Contains("json"),
                _ => new ProcessResult(0, secretJson ?? "", ""))
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Any(a => a.Contains("resourceVersion")),
                _ => new ProcessResult(0, secretJson is null ? "" : version.ToString(System.Globalization.CultureInfo.InvariantCulture), ""));
        var target = Target();
        var before = Config();
        before.Secrets.Backend = SecretBackendType.KubernetesSecret;
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();

        var after = Config("v2.0.0");
        after.Secrets.Backend = SecretBackendType.KubernetesSecret;
        after.Parameters["pg-password"] = "a-new-password";
        var snapshot = await target.CaptureAsync(Fixtures.ManifestWithSecret(), after, "pg", Ct);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();
        KubernetesSecret(secretJson!)["pg-password"].ShouldBe("a-new-password");
        RemoteFile("deployify/test/pg/deployment.yaml").ShouldContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
        _kubectl.Calls.Clear();

        await target.RestoreAsync(after, snapshot, Ct);

        KubernetesSecret(secretJson!)["pg-password"].ShouldBe(Fixtures.Secret);

        // The restored commit takes the stamp back off the pod template, so Argo CD rolls the pods, which read
        // the restored values, as it applies it: nothing restarts them before that.
        RemoteFile("deployify/test/pg/deployment.yaml").ShouldNotContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
        _kubectl.Calls.ShouldNotContain(c => c.Args.Contains("restart"));
    }

    [Fact]
    public async Task Restore_PutsTheRepositoryBack_EvenWhenTheSecretCantBe_AndSaysSo()
    {
        string? secretJson = null;
        var version = 0;
        var clusterDown = false;
        _kubectl
            .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains("pg-secrets") == true && s.Stdin.Contains("Secret"), s =>
            {
                if (clusterDown)
                {
                    return new ProcessResult(1, "", "error: the server is currently unable to handle the request");
                }

                if (s.Stdin != secretJson)
                {
                    secretJson = s.Stdin;
                    version++;
                }

                return new ProcessResult(0, version.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
            })
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Contains("json"),
                _ => new ProcessResult(0, secretJson ?? "", ""))
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Any(a => a.Contains("resourceVersion")),
                _ => new ProcessResult(0, secretJson is null ? "" : version.ToString(System.Globalization.CultureInfo.InvariantCulture), ""));
        var target = Target();
        var before = Config();
        before.Secrets.Backend = SecretBackendType.KubernetesSecret;
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();

        var after = Config("v2.0.0");
        after.Secrets.Backend = SecretBackendType.KubernetesSecret;
        after.Parameters["pg-password"] = "a-new-password";
        var snapshot = await target.CaptureAsync(Fixtures.ManifestWithSecret(), after, "pg", Ct);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();
        RemoteFile("deployify/test/pg/deployment.yaml").ShouldContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
        clusterDown = true;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => target.RestoreAsync(after, snapshot, Ct));

        // The manifests went back regardless (without the second deploy's secrets stamp), and the error says
        // the secrets didn't.
        RemoteFile("deployify/test/pg/deployment.yaml").ShouldNotContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
        ex.Message.ShouldContain("pg is back as it was in the repository");
        ex.Message.ShouldContain("couldn't be put back");
        ex.Message.ShouldContain("currently unable to handle the request");
        KubernetesSecret(secretJson!)["pg-password"].ShouldBe("a-new-password");
    }

    private static IReadOnlyDictionary<string, string> KubernetesSecret(string json)
        => Deployify.Target.Kubernetes.KubernetesSecretManifest.ReadData(json).ToDictionary(kv => kv.Key, kv => kv.Value.Reveal());

    /// <summary>
    /// Secrets in test-pg by name, as server-side apply leaves them, with a resource version that moves
    /// when one changes: the live pg-secrets and the copies a rollout keeps of it.
    /// </summary>
    private Dictionary<string, (string Json, int Version)> SecretStore()
    {
        var secrets = new Dictionary<string, (string Json, int Version)>(StringComparer.Ordinal);
        string? Named(ProcessSpec s) => secrets.Keys.Concat(["pg-secrets"]).FirstOrDefault(n => s.Args.Contains(n));
        _kubectl
            .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains("\"kind\":\"Secret\"") == true, s =>
            {
                var name = JsonDocument.Parse(s.Stdin!).RootElement.GetProperty("metadata").GetProperty("name").GetString()!;
                var version = secrets.TryGetValue(name, out var old) ? old.Json == s.Stdin ? old.Version : old.Version + 1 : 1;
                secrets[name] = (s.Stdin!, version);
                return new ProcessResult(0, version.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
            })
            .When(s => s.Args.Contains("secret") && s.Args.Contains("json") && Named(s) is not null,
                s => new ProcessResult(0, secrets.TryGetValue(Named(s)!, out var x) ? x.Json : "", ""))
            .When(s => s.Args.Contains("secret") && s.Args.Any(a => a.Contains("resourceVersion")) && Named(s) is not null,
                s => new ProcessResult(0, secrets.TryGetValue(Named(s)!, out var x)
                    ? x.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) : "", ""))
            // The copies, by their label, when old ones are pruned.
            .When(s => s.Args.Contains("secret") && s.Args.Contains("deployify/rollback-of=pg"),
                _ => new ProcessResult(0, string.Join(" ", secrets.Keys.Where(n => n.StartsWith("pg-secrets-rollback-", StringComparison.Ordinal))), ""));
        return secrets;
    }

    /// <summary>Deploys pg, captures a rollout of a new password, and deploys that; returns the rollout's snapshot.</summary>
    private async Task<(ServiceSnapshot Snapshot, EnvironmentConfig After)> DeployANewPasswordAsync(ArgoCdDeploymentTarget target)
    {
        var before = Config();
        before.Secrets.Backend = SecretBackendType.KubernetesSecret;
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), before, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();

        var after = Config("v2.0.0");
        after.Secrets.Backend = SecretBackendType.KubernetesSecret;
        after.Parameters["pg-password"] = "a-new-password";
        var snapshot = await target.CaptureAsync(Fixtures.ManifestWithSecret(), after, "pg", Ct);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, Ct);
        (await target.ApplyServiceAsync(Fixtures.ManifestWithSecret(), after, _dir.Path, "pg", Ct)).Success.ShouldBeTrue();
        return (snapshot, after);
    }

    [Fact]
    public async Task Restore_InALaterRun_PutsTheSecretBack_FromTheCopyKeptInTheCluster()
    {
        var secrets = SecretStore();
        var (snapshot, after) = await DeployANewPasswordAsync(Target());
        KubernetesSecret(secrets["pg-secrets"].Json)["pg-password"].ShouldBe("a-new-password");

        // The copy is in the cluster; the journal has its name and no value.
        var copy = snapshot.Data["secretBackup"];
        copy.ShouldStartWith("pg-secrets-rollback-g");
        KubernetesSecret(secrets[copy].Json)["pg-password"].ShouldBe(Fixtures.Secret);
        snapshot.Data.Values.ShouldAllBe(v => !v.Contains(Fixtures.Secret));

        // A new target remembers nothing, as after a crash or a lost lock.
        await Target().RestoreAsync(after, snapshot, Ct);

        KubernetesSecret(secrets["pg-secrets"].Json)["pg-password"].ShouldBe(Fixtures.Secret);
        RemoteFile("deployify/test/pg/deployment.yaml").ShouldNotContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
    }

    [Fact]
    public async Task Restore_InALaterRun_WithTheCopyGone_PutsTheRepositoryBack_AndSaysTheSecretDidnt()
    {
        var secrets = SecretStore();
        var (snapshot, after) = await DeployANewPasswordAsync(Target());
        secrets.Remove(snapshot.Data["secretBackup"]);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Target().RestoreAsync(after, snapshot, Ct));

        RemoteFile("deployify/test/pg/deployment.yaml").ShouldNotContain(Deployify.Target.Kubernetes.KubernetesServiceManifest.SecretsUpdatedAnnotation);
        ex.Message.ShouldContain("couldn't be put back");
        ex.Message.ShouldContain("is gone");
        KubernetesSecret(secrets["pg-secrets"].Json)["pg-password"].ShouldBe("a-new-password");
    }

    [Fact]
    public async Task APlan_WaitsWhileAnotherRunHasTheClone_InsteadOfWipingIt()
    {
        var target = Target();
        await ApplyServiceAsync(target, Config("v1.0.0"), "api");
        await target.GenerateAsync(Fixtures.Manifest(), Config("v2.0.0"), _dir.Path, Ct);

        // Another run (an apply mid-way) has the clone, with an uncommitted change in it.
        var other = new GitRunner(Checkout, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var held = await other.LockAsync(Ct);
        var changed = Path.Combine(Checkout, "deployify", "test", "api", "deployment.yaml");
        await File.AppendAllTextAsync(changed, "# the apply's change\n", Ct);

        var plan = target.DiffAsync(Fixtures.Manifest(), Config("v2.0.0"), _dir.Path, Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(600), Ct);

        plan.IsCompleted.ShouldBeFalse();
        (await File.ReadAllTextAsync(changed, Ct)).ShouldContain("# the apply's change"); // not reset under it
        await held.DisposeAsync();
        (await plan).ShouldContain(d => d.ServiceName == "api" && d.Kind == DiffKind.Changed);
    }

    [Fact]
    public async Task TheCloneLock_GivesUpWithAClearMessage_AndIsFreeAgainOnceReleased()
    {
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var first = new GitRunner(Checkout, logger);
        var second = new GitRunner(Checkout, logger) { LockTimeout = TimeSpan.FromMilliseconds(300) };

        var held = await first.LockAsync(Ct);
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => second.LockAsync(Ct));
        ex.Message.ShouldContain("Another Deployify run has been using the GitOps clone");

        await held.DisposeAsync();
        await using (await second.LockAsync(Ct))
        {
            File.Exists(second.LockFile).ShouldBeTrue();
        }

        File.Exists(first.LockFile).ShouldBeTrue(); // kept, so every run locks the same file
        Path.GetDirectoryName(first.LockFile).ShouldBe(Path.GetDirectoryName(Path.GetFullPath(Checkout))); // beside the clone, not in it
    }

    [Fact]
    public async Task Restore_OfANewService_RemovesItsFolderAndApplication()
    {
        var target = Target();
        await ApplyServiceAsync(target, Config(), "api");
        var snapshot = await target.CaptureAsync(Fixtures.Manifest(), Config(), "worker", Ct);
        await ApplyServiceAsync(target, Config(), "worker");

        (await target.RestoreAsync(Config(), snapshot, Ct)).ShouldBeNull();

        snapshot.Existed.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => RemoteFile("deployify/test/worker/deployment.yaml"));
        _kubectl.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("test-worker"));
    }

    [Fact]
    public async Task WithoutPush_ThereIsNoRollout()
        => (await Target().GetUnavailableReasonAsync(Config(push: false), Ct))!.ShouldContain("push is off");

    [Fact]
    public async Task WithoutAutoSync_ThereIsNoRollout_SinceArgoCdWouldNeverSyncTheCommit()
    {
        var manual = Config();
        manual.TargetConfig["argocd"] = Fixtures.Element(new { autoSync = false });

        (await Target().GetUnavailableReasonAsync(manual, Ct))!.ShouldContain("autoSync is off");
        (await Target().GetUnavailableReasonAsync(Config(), Ct)).ShouldBeNull();
    }

    private static string Application(string revision, string health) => JsonSerializer.Serialize(new
    {
        status = new
        {
            sync = new { status = "Synced", revision },
            health = new { status = health, message = "pods crash" },
            operationState = new { phase = "Succeeded", syncResult = new { revision } }
        }
    });

    private static string Git(string directory, params string[] args)
    {
        var result = ProcessRunner.Default.RunAsync(new ProcessSpec("git", ["-C", directory, .. args])).GetAwaiter().GetResult();
        return result.Ok ? result.Stdout : throw new InvalidOperationException(result.ErrorOrOutput);
    }

    /// <summary>The real git; everything else (kubectl) faked.</summary>
    private sealed class GitAndFakeKubectl(FakeProcessRunner fake) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken ct = default)
            => spec.FileName == "git" ? ProcessRunner.Default.RunAsync(spec, ct) : fake.RunAsync(spec, ct);
    }
}
