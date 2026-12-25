using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>Plan, apply, wait and destroy as git and kubectl calls.</summary>
public sealed class GitOpsDeploymentTargetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessSpec Git(FakeProcessRunner fake, string command)
        => fake.Calls.Single(c => c.FileName == "git" && c.Args.Contains(command));

    // ── apply ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CommitsTheFolders_Pushes_AndRegistersEachService()
    {
        var fake = Fixtures.Tools();
        using var dir = new TempDir();
        var checkout = dir.File("checkout");
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, checkout);
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success && r.DeploymentId == "commit/0123456");
        File.Exists(Path.Combine(checkout, "deployify", "test", "api", "deployment.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(checkout, "deployify", "test", "_registration", "worker.yaml")).ShouldBeTrue();

        Git(fake, "clone").Args.ShouldBe(["clone", "--no-checkout", "--", Fixtures.RepoUrl, checkout]);
        Git(fake, "commit").Args.ShouldContain("deployify/test");
        Git(fake, "push").Args.ShouldContain("HEAD:refs/heads/main");
        Git(fake, "push").Env!["GIT_TERMINAL_PROMPT"].ShouldBe("0");

        // Registered from the committed folder, after the push, with the environment's context.
        var applies = fake.Calls.Where(c => c.FileName == "kubectl" && c.Args.Contains("apply")).ToList();
        applies.Select(c => Path.GetFileName(c.Args[^1])).ShouldBe(["api.yaml", "worker.yaml"]);
        applies.ShouldAllBe(c => c.Args[0] == "--context" && c.Args[1] == "prod");
        fake.Calls.IndexOf(applies[0]).ShouldBeGreaterThan(fake.Calls.IndexOf(Git(fake, "push")));

        // Argo CD is asked to look now.
        fake.Calls.ShouldContain(c => c.Args.Contains("annotate") && c.Args.Contains("argocd.argoproj.io/refresh=normal"));
    }

    [Fact]
    public async Task Apply_OnANewBranch_StartsIt_WithAnOrphanCommit()
    {
        var fake = Fixtures.Tools(branchExists: false);
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"));
        var target = Fixtures.Flux(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        fake.Calls.ShouldContain(c => c.FileName == "git" && c.Args.Contains("--orphan"));
        fake.Calls.ShouldNotContain(c => c.FileName == "git" && c.Args.Contains("reset"));

        // Flux: the GitRepository goes first, then the Kustomizations.
        var applied = fake.Calls.Where(c => c.FileName == "kubectl" && c.Args.Contains("apply")).Select(c => Path.GetFileName(c.Args[^1])).ToList();
        applied.ShouldBe([GitOpsTree.EnvironmentFile, "api.yaml", "worker.yaml"]);
    }

    [Fact]
    public async Task Apply_WithNothingToCommit_DoesNotPush()
    {
        var fake = Fixtures.Tools(changes: false);
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success && r.DeploymentId == "commit/0123456");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("commit") || c.Args.Contains("push"));
    }

    [Fact]
    public async Task Apply_WithPushAndRegisterOff_OnlyCommits()
    {
        var fake = Fixtures.Tools();
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), push = false, register = false });
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        fake.Calls.ShouldContain(c => c.Args.Contains("commit"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("push"));
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl");
        // Remembered, so the next run doesn't reset the clone before the pipeline pushes it.
        File.ReadAllText(dir.File("checkout.unpushed")).ShouldBe($"{Fixtures.Commit}\nmain\ndeployify/test\n");
    }

    [Fact]
    public async Task Apply_WithoutPlan_AsksForPlanFirst()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"));

        var results = await Fixtures.Flux(Fixtures.Tools()).ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("deployify plan"));
    }

    [Fact]
    public async Task Apply_WithoutTheController_FailsWithAHint()
    {
        var fake = Fixtures.Tools().When(s => s.FileName == "kubectl" && s.Args.Contains("crd"), _ => new ProcessResult(0, "", ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("Argo CD is not installed") && r.Error.Contains("gitops.register"));
    }

    [Fact]
    public async Task Apply_WithoutGit_FailsEveryService_WithTheReason()
    {
        var fake = Fixtures.Tools();
        fake.Missing.Add("git");
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("needs git"));
    }

    [Fact]
    public async Task ARejectedPush_SaysToRunApplyAgain()
    {
        var fake = Fixtures.Tools().When(["push"], new ProcessResult(1, "", " ! [rejected] HEAD -> main (fetch first)"));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"));
        var target = Fixtures.Flux(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("Run apply again"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASecretChangedForAnApply_IsPutBack_WhenTheNewVersionIsntPushed(bool pushFails)
    {
        // The cluster holds the old password; apply changes it before committing.
        string? current = Deployify.Target.Kubernetes.KubernetesSecretManifest.Build("test-pg", "pg-secrets",
            new System.Collections.Generic.Dictionary<string, Deployify.Core.SecretBackends.SensitiveValue> { ["pg-password"] = new("old-password") });
        var version = 1;
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains("pg-secrets") == true && s.Stdin.Contains("Secret"), s =>
            {
                if (s.Stdin != current)
                {
                    current = s.Stdin;
                    version++;
                }

                return new ProcessResult(0, version.ToString(System.Globalization.CultureInfo.InvariantCulture), "");
            })
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Contains("json"), _ => new ProcessResult(0, current!, ""))
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Any(a => a.Contains("resourceVersion")),
                _ => new ProcessResult(0, version.ToString(System.Globalization.CultureInfo.InvariantCulture), ""))
            .When(s => s.FileName == "git" && s.Args.Contains("push"),
                _ => pushFails ? new ProcessResult(1, "", " ! [rejected] HEAD -> main (fetch first)") : new ProcessResult(0, "", ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"), backend: Deployify.Core.SecretBackends.SecretBackendType.KubernetesSecret);
        config.Parameters["pg-password"] = "new-password";
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);

        var password = Deployify.Target.Kubernetes.KubernetesSecretManifest.ReadData(current!)["pg-password"].Reveal();
        if (pushFails)
        {
            results.ShouldAllBe(r => !r.Success && r.Error!.Contains("Someone else pushed"));
            password.ShouldBe("old-password"); // the old pods keep the values they go with
        }
        else
        {
            results.ShouldAllBe(r => r.Success);
            password.ShouldBe("new-password");
        }
    }

    // ── secrets ──────────────────────────────────────────────────────────────

    /// <summary>A cluster holding pg's out-of-band Secret, as apply reads and writes it with kubectl.</summary>
    private sealed class SecretCluster
    {
        private int _version = 1;

        public SecretCluster(string password)
            => Json = Deployify.Target.Kubernetes.KubernetesSecretManifest.Build("test-pg", "pg-secrets",
                new System.Collections.Generic.Dictionary<string, Deployify.Core.SecretBackends.SensitiveValue> { ["pg-password"] = new(password) });

        public string Json { get; private set; }

        public string Password => Deployify.Target.Kubernetes.KubernetesSecretManifest.ReadData(Json)["pg-password"].Reveal();

        public FakeProcessRunner Tools() => Fixtures.Tools()
            .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains("pg-secrets") == true && s.Stdin.Contains("Secret"), s =>
            {
                if (s.Stdin != Json)
                {
                    Json = s.Stdin!;
                    _version++;
                }

                return new ProcessResult(0, Version, "");
            })
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Contains("json"), _ => new ProcessResult(0, Json, ""))
            .When(s => s.Args.Contains("secret") && s.Args.Contains("pg-secrets") && s.Args.Any(a => a.Contains("resourceVersion")),
                _ => new ProcessResult(0, Version, ""));

        private string Version => _version.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private sealed class FixedClock(System.DateTimeOffset now) : System.TimeProvider
    {
        public System.DateTimeOffset Now { get; set; } = now;

        public override System.DateTimeOffset GetUtcNow() => Now;
    }

    private static EnvironmentConfig SecretConfig(TempDir dir, string password)
    {
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            backend: Deployify.Core.SecretBackends.SecretBackendType.KubernetesSecret);
        config.Parameters["pg-password"] = password;
        return config;
    }

    private static string CommittedDeployment(TempDir dir) => dir.Read("checkout", "deployify", "test", "pg", "deployment.yaml");

    [Fact]
    public async Task Apply_WhenTheSecretsChange_StampsThePodTemplate_InsteadOfRestartingThePods()
    {
        // The controller rolls the pods when it applies the commit; a restart before that would start
        // the old version with the new values.
        var cluster = new SecretCluster("old-password");
        var fake = cluster.Tools();
        using var dir = new TempDir();
        var config = SecretConfig(dir, "new-password");
        var target = Fixtures.Argo(fake);
        target.Clock = new FixedClock(new System.DateTimeOffset(2026, 12, 24, 22, 0, 0, System.TimeSpan.Zero));
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);

        (await target.ApplyAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);

        cluster.Password.ShouldBe("new-password");
        CommittedDeployment(dir).ShouldContain("deployify/secrets-updated: \"2026-12-24T22:00:00.000Z\"");
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && c.Args.Contains("restart"));
    }

    [Fact]
    public async Task Apply_WhenTheSecretsDontChange_KeepsTheStampCommitted_AndPlanSeesNoChange()
    {
        var cluster = new SecretCluster("old-password");
        var fake = cluster.Tools();
        using var dir = new TempDir();
        var config = SecretConfig(dir, "new-password");
        var target = Fixtures.Argo(fake);
        var clock = new FixedClock(new System.DateTimeOffset(2026, 12, 24, 22, 0, 0, System.TimeSpan.Zero));
        target.Clock = clock;
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);
        await target.ApplyAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);

        // Later, with the same values: nothing about the pods changes.
        clock.Now = clock.Now.AddHours(1);
        var plan = await target.PlanAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);
        plan.Unchanged.ShouldBe(["pg"]);
        (await target.ApplyAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);
        CommittedDeployment(dir).ShouldContain("deployify/secrets-updated: \"2026-12-24T22:00:00.000Z\"");

        // New values: a new stamp, so the controller rolls the pods again.
        var changed = SecretConfig(dir, "newer-password");
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), changed, dir.Path, Ct);
        (await target.ApplyAsync(Fixtures.ManifestWithSecret(), changed, dir.Path, Ct)).ShouldAllBe(r => r.Success);
        CommittedDeployment(dir).ShouldContain("deployify/secrets-updated: \"2026-12-24T23:00:00.000Z\"");
    }

    [Fact]
    public async Task Apply_WithoutSecrets_WritesNoStamp()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(Fixtures.Tools());
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        dir.Read("checkout", "deployify", "test", "api", "deployment.yaml").ShouldNotContain("secrets-updated");
    }

    // ── wait ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Wait_ReportsEachService_AsArgoCdSeesIt()
    {
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("test-api"), _ => new ProcessResult(0, Application("Synced", "Healthy"), ""))
            .When(s => s.Args.Contains("get") && s.Args.Contains("test-worker"), _ => new ProcessResult(0, Application("Synced", "Degraded"), ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 5 });
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.Single(r => r.ServiceName == "api").Success.ShouldBeTrue();
        var worker = results.Single(r => r.ServiceName == "worker");
        worker.Success.ShouldBeFalse();
        worker.Error!.ShouldContain("degraded");
    }

    [Fact]
    public async Task Wait_IsSkipped_WhenArgoCdDoesntSyncOnItsOwn()
    {
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, Application("OutOfSync", "Healthy"), ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 30 },
            controller: new { autoSync = false });
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success); // committed and pushed, without waiting 30s for a sync nobody starts
        fake.Calls.ShouldNotContain(c => c.Args.Contains("get") && c.Args.Contains(ArgoCdManifests.Resource) && c.Args.Contains("test-api"));
    }

    private const string LaterCommit = "abcdef0123456789abcdef0123456789abcdef01";

    private static string FluxAt(string commit)
        => $$"""
            {
              "status": {
                "lastAppliedRevision": "main@sha1:{{commit}}",
                "lastAttemptedRevision": "main@sha1:{{commit}}",
                "conditions": [ { "type": "Ready", "status": "True", "reason": "ReconciliationSucceeded", "message": "Applied" } ]
              }
            }
            """;

    [Fact]
    public async Task Wait_CountsALaterCommit_ThatIncludesTheDeploysOwn()
    {
        // Another environment in the same repository pushed while this apply waited: Argo CD is at that commit.
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"),
                _ => new ProcessResult(0, Application("Synced", "Healthy", revision: LaterCommit), ""))
            .When(s => s.FileName == "git" && s.Args.Contains("merge-base"), _ => new ProcessResult(0, "", ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 5 });
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success && r.DeploymentId == "commit/0123456");
        // Asked once whether the deploy's commit comes before the controller's, then remembered.
        var ancestry = fake.Calls.Where(c => c.FileName == "git" && c.Args.Contains("merge-base")).ToList();
        ancestry.Count.ShouldBe(1);
        ancestry[0].Args.ShouldContain("--is-ancestor");
        ancestry[0].Args.ToList().IndexOf(Fixtures.Commit).ShouldBeLessThan(ancestry[0].Args.ToList().IndexOf(LaterCommit));
    }

    [Fact]
    public async Task Wait_OnFlux_CountsALaterCommit_ThatIncludesTheDeploysOwn()
    {
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, FluxAt(LaterCommit), ""))
            .When(s => s.FileName == "git" && s.Args.Contains("merge-base"), _ => new ProcessResult(0, "", ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 5 });
        var target = Fixtures.Flux(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        (await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);
    }

    [Fact]
    public async Task Wait_DoesntCountAnotherCommit_ThatDoesntIncludeTheDeploysOwn()
    {
        // An older commit, or one on a branch that was force-pushed over this deploy's.
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, FluxAt(LaterCommit), ""))
            .When(s => s.FileName == "git" && s.Args.Contains("merge-base"), _ => new ProcessResult(1, "", ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 1 },
            controller: new { timeout = "1s" });
        var target = Fixtures.Flux(fake);
        target.ControllerVerdictMargin = System.TimeSpan.Zero;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("did not finish") && r.Error.Contains("abcdef0"));
    }

    [Fact]
    public async Task Wait_GivesUp_AfterTheTimeout()
    {
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, Kustomization("main@sha1:fedcba9876543210", "True", "ReconciliationSucceeded"), ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 1 },
            controller: new { timeout = "1s" });
        var target = Fixtures.Flux(fake);
        target.ControllerVerdictMargin = System.TimeSpan.Zero;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("did not finish") && r.Error.Contains("fedcba9"));
    }

    [Fact]
    public async Task Wait_OnFlux_LastsPastFluxsTimeout_SoAFailureShowsAsFluxReportsIt()
    {
        // Flux reports HealthCheckFailed once flux.timeout has passed: a wait that gave up at the same time
        // would report a timeout instead.
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, clock.Elapsed < System.TimeSpan.FromSeconds(1.5)
                ? Kustomization("main@sha1:fedcba9876543210", "Unknown", "Progressing")
                : Kustomization("main@sha1:fedcba9876543210", "False", "HealthCheckFailed"), ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 1 },
            controller: new { timeout = "2s" });
        var target = Fixtures.Flux(fake);
        target.PollInterval = System.TimeSpan.FromMilliseconds(100);
        target.ControllerVerdictMargin = System.TimeSpan.Zero;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        clock.Restart();

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("HealthCheckFailed"));
    }

    /// <summary>api's new pods crash; Argo CD still says Progressing, as it does until the Deployment's deadline.</summary>
    private static FakeProcessRunner CrashingApi()
        => Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains("-o"), _ => new ProcessResult(0, Application("Synced", "Progressing"), ""))
            .When(s => s.Args.Contains("deployments.apps") && s.Args.Contains("test-api"), _ => new ProcessResult(0, NewPodsStatusTests.Deployment(), ""))
            .When(s => s.Args.Contains("replicasets.apps") && s.Args.Contains("test-api"), _ => new ProcessResult(0, NewPodsStatusTests.ReplicaSets, ""))
            .When(s => s.Args.Contains("pods") && s.Args.Contains("test-api"), _ => new ProcessResult(0, NewPodsStatusTests.Pods(
                NewPodsStatusTests.Pod("api-old-1", "old"),
                NewPodsStatusTests.Pod("api-new-1", "new", "CrashLoopBackOff", "back-off", exitCode: 1)), ""));

    [Fact]
    public async Task Wait_FailsAServiceWhoseNewPodsCrash_WithoutWaitingForArgoCdsDeadline()
    {
        var fake = CrashingApi();
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), wait = true, waitTimeoutSeconds = 2 });
        var target = Fixtures.Argo(fake);
        target.PollInterval = System.TimeSpan.FromMilliseconds(50);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        // The cluster says so, not Argo CD, which still reports Progressing.
        results.Single(r => r.ServiceName == "api").Error.ShouldBe("pod api-new-1: container api is in CrashLoopBackOff (it exited with code 1, Error)");
        // worker's pods are fine: it waits on, until the timeout here.
        results.Single(r => r.ServiceName == "worker").Error!.ShouldContain("did not finish");
    }

    [Fact]
    public async Task TheRolloutsHealthGate_SeesANewPodCrash_Too()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));

        var seen = await Fixtures.Argo(CrashingApi()).ObserveAsync(config, "api", Fixtures.Commit, Ct);

        seen.State.ShouldBe(HealthState.Failed);
        seen.Detail!.ShouldContain("CrashLoopBackOff");
    }

    [Fact]
    public async Task ThePodsAreNotRead_BeforeArgoCdHasAppliedTheCommit()
    {
        // OutOfSync at the commit: the Deployment and its pods are still the old version's.
        var fake = CrashingApi()
            .When(s => s.Args.Contains(ArgoCdManifests.Resource), _ => new ProcessResult(0, $$"""
                {
                  "status": {
                    "sync": { "status": "OutOfSync", "revision": "{{Fixtures.Commit}}" },
                    "health": { "status": "Healthy" },
                    "operationState": { "phase": "Succeeded", "syncResult": { "revision": "fedcba9876543210" } }
                  }
                }
                """, ""));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));

        var seen = await Fixtures.Argo(fake).ObserveAsync(config, "api", Fixtures.Commit, Ct);

        seen.State.ShouldBe(HealthState.Progressing);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("pods"));
    }

    // ── plan / diff ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Diff_ComparesWithWhatIsCommitted()
    {
        var fake = Fixtures.Tools();
        using var dir = new TempDir();
        var checkout = dir.File("checkout");
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, checkout);
        var target = Fixtures.Argo(fake);

        // Committed: api exactly as generated, worker with an edited deployment, "old" (a service Deployify
        // committed that the AppHost no longer has), and "monitoring", a Kustomize folder of someone else's.
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        var environment = Path.Combine(checkout, "deployify", "test");
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), environment, ["api", "worker"], Ct);
        File.AppendAllText(Path.Combine(environment, "worker", "deployment.yaml"), "# edited\n");
        Directory.CreateDirectory(Path.Combine(environment, "old"));
        File.WriteAllText(Path.Combine(environment, "old", "kustomization.yaml"), "resources: []\n");
        File.WriteAllText(GitOpsTree.RegistrationFile(environment, "old"), "metadata:\n  name: test-old\n");
        Directory.CreateDirectory(Path.Combine(environment, "monitoring"));
        File.WriteAllText(Path.Combine(environment, "monitoring", "kustomization.yaml"), "resources: []\n");

        var plan = await target.PlanAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        plan.Unchanged.ShouldBe(["api"]);
        plan.ToUpdate.ShouldBe(["worker"]);
        plan.ToDelete.ShouldBe(["old"]);
        (await target.ListManagedAsync(config, Ct)).Select(m => m.Name).ShouldBe(["api", "old", "worker"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("clone"));
    }

    [Fact]
    public async Task Diff_WhenTheRepositoryCantBeRead_IsUnknown()
    {
        var fake = Fixtures.Tools().When(["fetch"], new ProcessResult(128, "", "fatal: Authentication failed"));
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"));

        var diff = await Fixtures.Flux(fake).DiffAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        diff.ShouldAllBe(d => d.Kind == DiffKind.Unknown && d.Reason!.Contains("Authentication failed"));
    }

    [Fact]
    public async Task Diff_OnANewBranch_AddsEveryService()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"));

        var plan = await Fixtures.Flux(Fixtures.Tools(branchExists: false)).PlanAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        plan.ToCreate.ShouldBe(["api", "worker"], ignoreOrder: true);
    }

    // ── destroy / prune ──────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteService_RemovesTheApplicationFirst_ThenTheFolder()
    {
        var fake = Fixtures.Tools();
        using var dir = new TempDir();
        var checkout = dir.File("checkout");
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, checkout);
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        var environment = Path.Combine(checkout, "deployify", "test");
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), environment, ["api", "worker"], Ct);

        (await target.ListManagedAsync(config, Ct)).Select(m => m.Name).ShouldBe(["api", "worker"]);

        await target.DeleteServiceAsync(config, "worker", new DeleteOptions(), Ct);

        var delete = fake.Calls.Single(c => c.FileName == "kubectl" && c.Args.Contains("delete"));
        delete.Args.ShouldContain(ArgoCdManifests.Resource);
        delete.Args.ShouldContain("test-worker");
        delete.Args.ShouldContain("argocd");
        fake.Calls.IndexOf(delete).ShouldBeLessThan(fake.Calls.IndexOf(Git(fake, "commit")));
        Directory.Exists(Path.Combine(environment, "worker")).ShouldBeFalse();
        File.Exists(GitOpsTree.RegistrationFile(environment, "worker")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(environment, "kustomization.yaml")).ShouldNotContain("worker");
        Git(fake, "push").ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DeleteService_OnFlux_IsRefused_WhenItsKustomizationWouldLeaveItRunning(bool prune, bool refused)
    {
        var fake = Fixtures.Tools()
            .When(s => s.Args.Contains("get") && s.Args.Contains(FluxManifests.KustomizationResource) && s.Args.Contains("test-worker"),
                _ => new ProcessResult(0, $$"""{ "metadata": { "name": "test-worker" }, "spec": { "prune": {{(prune ? "true" : "false")}} } }""", ""));
        using var dir = new TempDir();
        var checkout = dir.File("checkout");
        var config = Fixtures.Config(DeploymentTargetType.Flux, checkout);
        var target = Fixtures.Flux(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        var environment = Path.Combine(checkout, "deployify", "test");
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), environment, ["api", "worker"], Ct);

        var delete = target.DeleteServiceAsync(config, "worker", new DeleteOptions(), Ct);

        if (refused)
        {
            (await Should.ThrowAsync<System.InvalidOperationException>(delete)).Message.ShouldContain("prune off");
            fake.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
            Directory.Exists(Path.Combine(environment, "worker")).ShouldBeTrue();
            fake.Calls.ShouldNotContain(c => c.FileName == "git" && c.Args.Contains("commit"));
        }
        else
        {
            await delete;
            fake.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("test-worker"));
            Directory.Exists(Path.Combine(environment, "worker")).ShouldBeFalse();
        }
    }

    // ── status ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Synced", "Healthy", null, HealthState.Healthy)]
    [InlineData("OutOfSync", "Healthy", null, HealthState.Progressing)]
    [InlineData("Synced", "Progressing", null, HealthState.Progressing)]
    [InlineData("Synced", "Degraded", null, HealthState.Failed)]
    [InlineData("OutOfSync", "Missing", "Failed", HealthState.Failed)]
    // Synced and Healthy while the operation still runs: a later wave, or PruneLast's pruning, isn't done.
    [InlineData("Synced", "Healthy", "Running", HealthState.Progressing)]
    [InlineData("Synced", "Healthy", "Terminating", HealthState.Progressing)]
    public void ArgoCd_Status(string sync, string health, string? phase, HealthState expected)
        => ArgoCdManifests.Evaluate(Application(sync, health, phase), Fixtures.Commit).State.ShouldBe(expected);

    [Fact]
    public void ArgoCd_AtAnOlderCommit_IsStillProgressing()
        => ArgoCdManifests.Evaluate(Application("Synced", "Healthy", revision: "fedcba9876543210"), Fixtures.Commit)
            .State.ShouldBe(HealthState.Progressing);

    [Theory]
    [InlineData("main@sha1:0123456789abcdef0123456789abcdef01234567", "True", "ReconciliationSucceeded", HealthState.Healthy)]
    [InlineData("main/0123456789abcdef0123456789abcdef01234567", "True", "ReconciliationSucceeded", HealthState.Healthy)]
    [InlineData("main@sha1:fedcba9876543210", "True", "ReconciliationSucceeded", HealthState.Progressing)]
    [InlineData("main@sha1:0123456789abcdef0123456789abcdef01234567", "Unknown", "Progressing", HealthState.Progressing)]
    [InlineData("main@sha1:fedcba9876543210", "False", "HealthCheckFailed", HealthState.Failed)]
    [InlineData("main@sha1:0123456789abcdef0123456789abcdef01234567", "False", "PruneFailed", HealthState.Failed)]
    public void Flux_Status(string applied, string ready, string reason, HealthState expected)
        => FluxManifests.Evaluate(Kustomization(applied, ready, reason), Fixtures.Commit).State.ShouldBe(expected);

    [Fact]
    public void AMissingObject_IsProgressing()
    {
        ArgoCdManifests.Evaluate(null, Fixtures.Commit).State.ShouldBe(HealthState.Progressing);
        FluxManifests.Evaluate(null, Fixtures.Commit).State.ShouldBe(HealthState.Progressing);
    }

    private static string Application(string sync, string health, string? phase = null, string revision = Fixtures.Commit)
        => $$"""
            {
              "status": {
                "sync": { "status": "{{sync}}", "revision": "{{revision}}" },
                "health": { "status": "{{health}}", "message": "pods crash" },
                "operationState": { "phase": "{{phase ?? "Succeeded"}}", "message": "boom", "syncResult": { "revision": "{{revision}}" } }
              }
            }
            """;

    /// <summary>A Kustomization that last applied <paramref name="applied"/> and is attempting the test commit.</summary>
    private static string Kustomization(string applied, string ready, string reason)
        => $$"""
            {
              "status": {
                "lastAppliedRevision": "{{applied}}",
                "lastAttemptedRevision": "main@sha1:{{Fixtures.Commit}}",
                "conditions": [ { "type": "Ready", "status": "{{ready}}", "reason": "{{reason}}", "message": "details" } ]
              }
            }
            """;
}
