using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

/// <summary>Plan, apply, rollout and destroy as helm and kubectl calls.</summary>
public sealed class HelmDeploymentTargetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static string Deployment(long generation)
        => "{\"metadata\":{\"name\":\"api\",\"generation\":" + generation + "},\"spec\":{\"replicas\":1},\"status\":{}}";

    private static string Status(int revision, string status = "deployed")
        => "{\"name\":\"api\",\"namespace\":\"test-api\",\"version\":" + revision + ",\"info\":{\"status\":\"" + status + "\"}}";

    private static ProcessResult NotFound() => new(1, "", "Error: release: not found");

    /// <summary>
    /// A helm with no release unless a test says otherwise: an apply looks at the release first, for
    /// one an interrupted run left pending.
    /// </summary>
    private static FakeProcessRunner Helm()
        => new FakeProcessRunner().When(c => c.FileName == "helm" && c.Args.Contains("status"), _ => NotFound());

    /// <summary>A cluster with the given releases (name, namespace) and Deployify's namespaces.</summary>
    private static FakeProcessRunner Cluster(params (string Name, string Namespace)[] releases)
        => Helm()
            // helm list answers for the one namespace it is asked about, as RBAC scoped to namespaces allows.
            .When(c => c.FileName == "helm" && c.Args.Contains("list") && !c.Args.Contains("--all-namespaces"), c =>
            {
                var ns = c.Args[c.Args.ToList().IndexOf("--namespace") + 1];
                return Ok("[" + string.Join(",", releases.Where(r => r.Namespace == ns).Select(r =>
                    $$"""{"name":"{{r.Name}}","namespace":"{{r.Namespace}}","revision":"3","status":"deployed"}""")) + "]");
            })
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                Ok(KubernetesNamespaceList.Of("test", [.. releases.Select(r => r.Namespace)])));

    private static ProcessSpec HelmCall(FakeProcessRunner fake, string command)
        => fake.Calls.Single(c => c.FileName == "helm" && c.Args.Contains(command));

    // ── apply ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesTheNamespace_ThenUpgradesOrInstallsTheRelease()
    {
        var fake = Helm();
        using var dir = new TempDir();
        var target = Target(fake);
        var config = Fixtures.Config();
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        var upgrade = fake.Calls.First(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("api")).Args.ToList();
        upgrade.ShouldBe(["upgrade", "--install", "api", dir.File("helm", "api"), "--namespace", "test-api", "--history-max", "10"]);

        // The namespace is applied (with Deployify's label) before the release that lives in it.
        var nsApply = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Stdin is { } s && s.Contains("\"test-api\"") && s.Contains("Namespace"));
        nsApply.ShouldBeGreaterThanOrEqualTo(0);
        fake.Calls[nsApply].Stdin!.ShouldContain("app.kubernetes.io/managed-by");
        nsApply.ShouldBeLessThan(fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("api")));
    }

    [Fact]
    public async Task Apply_PassesTheContext_AndWaitWhenConfigured()
    {
        var fake = Helm();
        using var dir = new TempDir();
        var target = Target(fake);
        var config = Fixtures.Config(context: "prod", helm: new { wait = true, timeout = "2m", historyMax = 3 });
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var args = fake.Calls.First(c => c.FileName == "helm" && c.Args.Contains("upgrade")).Args.ToList();
        args.Take(2).ShouldBe(["--kube-context", "prod"]);
        args.ShouldContain("--wait");
        args[args.IndexOf("--timeout") + 1].ShouldBe("2m");
        args[args.IndexOf("--history-max") + 1].ShouldBe("3");
    }

    [Fact]
    public async Task Apply_WithoutAChart_AsksForPlanFirst()
    {
        using var dir = new TempDir();

        var results = await Target(Helm()).ApplyAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("deployify plan"));
    }

    [Fact]
    public async Task Apply_WithoutHelm_FailsEveryService_WithTheReason()
    {
        var fake = Helm();
        fake.Missing.Add("helm");
        using var dir = new TempDir();

        var results = await Target(fake).ApplyAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("needs helm"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("upgrade"));
    }

    [Fact]
    public async Task AFailedUpgrade_IsReported_WithHelmsError()
    {
        var fake = Helm().When(["upgrade", "--install"], new ProcessResult(1, "", "Error: UPGRADE FAILED: boom"));
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("UPGRADE FAILED"));
    }

    [Fact]
    public async Task HelmOutput_IsNeverLogged_ForCallsThatCanCarrySecrets()
    {
        var fake = Helm();
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        await target.ApplyAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        HelmCall(fake, "upgrade").Sensitive.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_RemovesKeysTheChartNoLongerHas_AfterTheUpgrade()
    {
        // An earlier chart held the values as stringData, which Helm's merge never removes from data.
        var fake = Helm()
            .When(["get", "secret", "pg-secrets", "-n", "test-pg", "-o", "json"],
                Ok("""{"metadata":{},"data":{"POSTGRES_PASSWORD":"eA==","OLD_KEY":"eQ=="}}"""));
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        await target.ApplyAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        var upgrade = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("upgrade"));
        var patch = fake.Calls.FindIndex(c => c.Args.Contains("patch") && c.Args.Contains("pg-secrets"));
        patch.ShouldBeGreaterThan(upgrade);
        fake.Calls[patch].Args[^1].ShouldBe("""{"data":{"OLD_KEY":null}}""");
    }

    [Theory]
    [InlineData("8", true)]
    [InlineData("7", false)]
    public async Task Apply_RestartsThePods_WhenTheInlineSecretGotANewVersion(string after, bool restarts)
    {
        // The inline Secret is part of the chart, so only its version tells whether the upgrade changed it.
        var version = "7";
        var fake = Helm()
            .When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}") && c.Args.Contains("pg-secrets"), _ => Ok(version))
            .When(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("pg"), _ => { version = after; return Ok(); });
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        await target.ApplyAsync(Fixtures.ManifestWithSecret(), Fixtures.Config(), dir.Path, Ct);

        fake.Calls.Any(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/pg", "-n", "test-pg" })).ShouldBe(restarts);
    }

    // ── plan / diff ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Diff_AddsChangesAndRemoves_ByRelease()
    {
        var fake = Cluster(("api", "test-api"), ("old", "test-old"), ("someone-else", "other"))
            .When(["diff", "upgrade", "api"], new ProcessResult(2, "-  replicas: 1\n+  replicas: 2", ""));
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        entries.Single(e => e.ServiceName == "api").Kind.ShouldBe(DiffKind.Changed);
        entries.Single(e => e.ServiceName == "worker").Kind.ShouldBe(DiffKind.Added);
        entries.Single(e => e.ServiceName == "old").Kind.ShouldBe(DiffKind.Removed);
        // A release outside Deployify's layout is never ours to remove.
        entries.ShouldNotContain(e => e.ServiceName == "someone-else");
        fake.Single("diff", "upgrade").Args.ShouldContain("--detailed-exitcode");
    }

    [Fact]
    public async Task Diff_ComparesWithTheLiveObjects_NotHelmsStoredManifest()
    {
        // Otherwise a kubectl edit or scale, which the next upgrade reverts, never shows in plan or drift.
        var fake = Cluster(("api", "test-api")).When(["diff", "upgrade"], Ok());
        using var dir = new TempDir();

        await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        fake.Single("diff", "upgrade").Args.ShouldContain("--three-way-merge");
    }

    [Fact]
    public async Task Diff_OfAReleaseRemovedWhileComparing_IsUnknown_NotEverythingAdded()
    {
        // helm list found the release; by the time helm diff ran it was uninstalled. With
        // --allow-unreleased helm-diff would diff a new install and the service would look changed.
        var fake = Cluster(("api", "test-api")).When(["diff", "upgrade"], new ProcessResult(1, "",
            "********************\n\n\tRelease was not present in Helm.  Include the `--allow-unreleased` to perform diff without exiting in error.\n\n********************\nError: release: not found"));
        using var dir = new TempDir();

        var api = (await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct)).Single(e => e.ServiceName == "api");

        fake.Single("diff", "upgrade").Args.ShouldNotContain("--allow-unreleased");
        api.Kind.ShouldBe(DiffKind.Unknown);
        api.Reason.ShouldBe("its release was removed while comparing; compare again");
    }

    [Fact]
    public async Task Diff_WithAHelmDiffTooOldForThreeWayMerge_IsUnknown_AndSaysToUpdateIt()
    {
        var fake = Cluster(("api", "test-api"))
            .When(["diff", "upgrade"], new ProcessResult(1, "", "Error: unknown flag: --three-way-merge"));
        using var dir = new TempDir();

        var api = (await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct)).Single(e => e.ServiceName == "api");

        api.Kind.ShouldBe(DiffKind.Unknown);
        api.Reason!.ShouldContain("helm plugin update diff");
    }

    [Fact]
    public async Task Diff_ReportsASecretOutsideTheChart_ThatWouldChange()
    {
        // helm diff finds the release identical; the out-of-band Secret apply writes has an old value.
        var config = Fixtures.Config();
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        config.Parameters["pg-password"] = "New-pw";
        var fake = Cluster(("pg", "test-pg")).When(["diff", "upgrade"], Ok())
            .When(["get", "secret", "pg-secrets", "-n", "test-pg", "-o", "json"],
                Ok("{\"metadata\":{},\"data\":{\"pg-password\":\"" + Convert.ToBase64String("Old-pw"u8.ToArray()) + "\"}}"));
        using var dir = new TempDir();

        var pg = (await Target(fake).DiffAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct)).Single(e => e.ServiceName == "pg");

        pg.Kind.ShouldBe(DiffKind.Changed);
        pg.NewValue.ShouldBe("~ Secret pg-secrets: pg-password changed");
    }

    [Fact]
    public async Task Diff_OfAnUnreachableCluster_IsUnknown_NotAFirstDeploy()
    {
        var fake = Helm()
            .When(["get", "namespaces"], new ProcessResult(1, "", "Unable to connect to the server: dial tcp: i/o timeout"));
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        entries.ShouldNotBeEmpty();
        entries.ShouldAllBe(e => e.Kind == DiffKind.Unknown);
        entries.ShouldAllBe(e => e.Reason!.StartsWith("could not reach the cluster: kubectl could not list namespaces"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("diff") && c.Args.Contains("upgrade"));
    }

    [Fact]
    public async Task Diff_ReadsReleasesOnlyInDeployifysNamespaces_NeverAcrossTheCluster()
    {
        // Helm keeps releases as Secrets: --all-namespaces needs the right to list every Secret in the cluster.
        var fake = Cluster(("api", "test-api"), ("old", "test-old")).When(["diff", "upgrade"], Ok());
        using var dir = new TempDir();

        await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        var lists = fake.Calls.Where(c => c.FileName == "helm" && c.Args.Contains("list")).ToList();
        lists.ShouldNotContain(c => c.Args.Contains("--all-namespaces") || c.Args.Contains("-A"));
        // Only a service's own namespace, and only one that exists: worker and redis have none yet.
        lists.Select(c => c.Args[c.Args.ToList().IndexOf("--namespace") + 1]).ShouldBe(["test-api"]);
    }

    [Fact]
    public async Task Diff_WhenOneNamespacesReleasesCantBeListed_OnlyThatServiceIsUnknown()
    {
        var fake = Cluster(("api", "test-api"), ("worker", "test-worker"))
            .When(c => c.FileName == "helm" && c.Args.Contains("list") && c.Args.Contains("test-worker"),
                _ => new ProcessResult(1, "", "Error: list: failed to list: secrets is forbidden: User \"ci\" cannot list resource \"secrets\" in the namespace \"test-worker\""))
            .When(["diff", "upgrade"], Ok());
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        var worker = entries.Single(e => e.ServiceName == "worker");
        worker.Kind.ShouldBe(DiffKind.Unknown);
        worker.Reason!.ShouldContain("could not list the releases in test-worker");
        worker.Reason!.ShouldContain("forbidden");
        entries.Single(e => e.ServiceName == "api").Kind.ShouldBe(DiffKind.Unchanged);
    }

    [Fact]
    public async Task Diff_ANamespaceWithoutARelease_IsAdded_AndOneOfAServiceThatLeft_IsRemoved_AsPruneSeesIt()
    {
        // test-worker is there, but the apply stopped before helm ran; test-gone's release was uninstalled
        // by hand, and prune would still delete the namespace.
        var fake = Helm()
            .When(c => c.FileName == "helm" && c.Args.Contains("list"), _ => Ok("[]"))
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                Ok(KubernetesNamespaceList.Of("test", "test-worker", "test-gone")));
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        entries.Single(e => e.ServiceName == "worker").Kind.ShouldBe(DiffKind.Added);
        entries.Single(e => e.ServiceName == "gone").Kind.ShouldBe(DiffKind.Removed);
    }

    [Fact]
    public async Task Diff_ReportsUnchanged_WhenHelmDiffFindsNothing()
    {
        var fake = Cluster(("api", "test-api")).When(["diff", "upgrade"], Ok());
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        entries.Single(e => e.ServiceName == "api").Kind.ShouldBe(DiffKind.Unchanged);
    }

    [Fact]
    public async Task Diff_WithoutTheHelmDiffPlugin_IsUnknown_AndSaysHowToInstallIt()
    {
        var fake = Cluster(("api", "test-api"))
            .When(["diff", "upgrade"], new ProcessResult(1, "", "Error: unknown command \"diff\" for \"helm\""));
        using var dir = new TempDir();

        var api = (await Target(fake).DiffAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct)).Single(e => e.ServiceName == "api");

        api.Kind.ShouldBe(DiffKind.Unknown);
        api.Reason!.ShouldContain("helm plugin install");
    }

    [Fact]
    public async Task Plan_WithoutHelm_IsUnknown_RatherThanGuessed()
    {
        var fake = Helm();
        fake.Missing.Add("helm");
        using var dir = new TempDir();

        var plan = await Target(fake).PlanAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        plan.UnknownCount.ShouldBe(3);
        plan.IsUpToDate.ShouldBeFalse();
    }

    // ── rollout ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capture_RecordsTheReleaseRevision()
    {
        var fake = Helm().When(["status", "api"], Ok(Status(3)));

        var snapshot = await Target(fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct);

        snapshot.Existed.ShouldBeTrue();
        snapshot.Revision.ShouldBe("3");
        snapshot.Data["namespace"].ShouldBe("test-api");
    }

    [Fact]
    public async Task Capture_OfANewService_HasNothingToGoBackTo()
    {
        var fake = Helm().When(["status", "api"], new ProcessResult(1, "", "Error: release: not found"));

        var snapshot = await Target(fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct);

        snapshot.Existed.ShouldBeFalse();
    }

    private const string LoginPluginMissing =
        "Error: Kubernetes cluster unreachable: Get \"https://10.0.0.1/version\": getting credentials: exec: executable " +
        "gke-gcloud-auth-plugin not found\n\nIt looks like you are trying to use a client-go credential plugin that is not installed.";

    [Theory]
    [InlineData("Error: release: not found", true)]
    [InlineData("Error: uninstall: Release not loaded: api: release: not found", true)]
    [InlineData("Error: exec: \"kubelogin\": executable file not found in $PATH", false)]
    [InlineData(LoginPluginMissing, false)]
    [InlineData("Error: context \"prod\" not found", false)]
    public void OnlyHelmsOwnNotFound_MeansNoRelease(string stderr, bool noRelease)
        => HelmRunner.IsNotFound(stderr).ShouldBe(noRelease);

    [Fact]
    public async Task Capture_WhenTheClusterLoginFails_Throws_RatherThanTakeTheReleaseForNew()
    {
        // Taken for a new service, a failed rollout would uninstall a release that is there.
        var fake = Helm().When(["status", "api"], new ProcessResult(1, "", LoginPluginMissing));

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct));

        error.Message.ShouldContain("gke-gcloud-auth-plugin");
    }

    [Fact]
    public async Task Uninstall_WhenTheClusterLoginFails_Throws_RatherThanReportItGone()
    {
        var fake = Helm().When(["uninstall", "api"], new ProcessResult(1, "", LoginPluginMissing));
        var runner = new HelmRunner(new Kubernetes.KubernetesTargetConfig(), new HelmTargetConfig(), NullLogger.Instance, fake);

        await Should.ThrowAsync<InvalidOperationException>(() => runner.UninstallAsync("api", "test-api", Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("three")]
    [InlineData("0")]
    public async Task Restore_OfAReleaseThatExisted_WithoutARevisionToGoBackTo_Throws_AndUninstallsNothing(string? revision)
    {
        var fake = Helm()
            .When(["status", "api"], Ok(Status(4)))
            .When(["get", "deployment", "api"], Ok(Deployment(9)));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = revision, Data = { ["namespace"] = "test-api" } };

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct));

        error.Message.ShouldContain("no release revision to go back to");
        fake.Calls.ShouldNotContain(c => c.FileName == "helm" && (c.Args.Contains("uninstall") || c.Args.Contains("rollback")));
    }

    [Fact]
    public async Task Capture_Throws_WhenHelmCantAskTheCluster()
    {
        var fake = Helm().When(["status", "api"], new ProcessResult(1, "", "Error: Kubernetes cluster unreachable"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct));
    }

    [Fact]
    public async Task ApplyService_ReturnsTheDeploymentGeneration_ForTheHealthGate()
    {
        var fake = Helm().When(["get", "deployment", "api"], Ok(Deployment(7)));
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, "api", Ct);

        applied.Success.ShouldBeTrue();
        applied.Revision.ShouldBe("7");
    }

    [Fact]
    public async Task Restore_RollsTheReleaseBack_AndWaitsOnTheNewGeneration()
    {
        var fake = Helm()
            .When(["status", "api"], Ok(Status(4)))
            .When(["get", "deployment", "api"], Ok(Deployment(9)));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        var revision = await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct);

        HelmCall(fake, "rollback").Args.ToList().ShouldBe(["rollback", "api", "3", "--namespace", "test-api", "--history-max", "10"]);
        revision.ShouldBe("9");
    }

    [Fact]
    public async Task Restore_PutsTheOutOfBandSecretBack_AndRestartsThePodsAfterTheRollback()
    {
        // helm rollback keeps the restartedAt annotation the apply added, so it may leave the pods as they are.
        var config = Fixtures.Config();
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        config.Parameters["pg-password"] = "New-pw";
        var fake = Helm()
            .When(["status", "pg"], Ok(Status(3)))
            .When(["get", "deployment", "pg"], Ok(Deployment(9)))
            .When(["get", "secret", "pg-secrets", "-n", "test-pg", "-o", "json"],
                Ok("{\"data\":{\"pg-password\":\"" + Convert.ToBase64String("Old-pw"u8.ToArray()) + "\"}}"))
            .When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}"), _ => Ok("7"))
            .When(c => c.Args.Contains("--server-side"), _ => Ok("8"));
        var target = Target(fake);
        var snapshot = await target.CaptureAsync(Fixtures.ManifestWithSecret(), config, "pg", Ct);
        fake.When(["status", "pg"], Ok(Status(4))); // the rollout's upgrade

        await target.RestoreAsync(config, snapshot, Ct);

        var restore = fake.Calls.FindIndex(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("pg-secrets"));
        var rollback = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("rollback"));
        var restart = fake.Calls.FindIndex(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/pg", "-n", "test-pg" }));
        restore.ShouldBeGreaterThanOrEqualTo(0);
        rollback.ShouldBeGreaterThan(restore);
        restart.ShouldBeGreaterThan(rollback);
    }

    private static EnvironmentConfig OutOfBandConfig()
    {
        var config = Fixtures.Config();
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        config.Parameters["pg-password"] = "New-pw";
        return config;
    }

    private static string SecretJson(string password)
        => "{\"data\":{\"pg-password\":\"" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(password)) + "\"}}";

    [Fact]
    public async Task Capture_KeepsACopyOfTheOutOfBandSecret_InTheCluster_AndOnlyItsNameInTheJournal()
    {
        var fake = Helm()
            .When(["status", "pg"], Ok(Status(3)))
            .When(["get", "deployment", "pg"], Ok(Deployment(9)))
            .When(["get", "secret", "pg-secrets", "-n", "test-pg", "-o", "json"], Ok(SecretJson("Old-pw")))
            .When(c => c.Args.Contains("--server-side"), _ => Ok("8"));

        var snapshot = await Target(fake).CaptureAsync(Fixtures.ManifestWithSecret(), OutOfBandConfig(), "pg", Ct);

        snapshot.Data["secretBackup"].ShouldBe("pg-secrets-rollback-g9");
        var copy = fake.Calls.Single(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("pg-secrets-rollback-g9"));
        copy.Stdin!.ShouldContain("deployify/rollback-of");
        // The journal is written to the state backend: no value goes there.
        var encoded = Convert.ToBase64String("Old-pw"u8.ToArray());
        snapshot.Data.Values.ShouldAllBe(v => !v.Contains("Old-pw") && !v.Contains(encoded));
    }

    [Fact]
    public async Task Restore_InALaterProcess_PutsTheOutOfBandSecretBack_FromTheCopy()
    {
        // A new target has nothing in memory, as after a crash or a lost lock.
        var fake = Helm()
            .When(["status", "pg"], Ok(Status(4)))
            .When(["get", "deployment", "pg"], Ok(Deployment(9)))
            .When(["get", "secret", "pg-secrets-rollback-g9", "-n", "test-pg", "-o", "json"], Ok(SecretJson("Old-pw")))
            .When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}"), _ => Ok("7"))
            .When(c => c.Args.Contains("--server-side"), _ => Ok("8"));
        var snapshot = new ServiceSnapshot
        {
            ServiceName = "pg", Existed = true, Revision = "3",
            Data = { ["namespace"] = "test-pg", ["secretBackup"] = "pg-secrets-rollback-g9" }
        };

        await Target(fake).RestoreAsync(OutOfBandConfig(), snapshot, Ct);

        var restore = fake.Calls.FindIndex(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("\"name\":\"pg-secrets\""));
        var rollback = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("rollback"));
        restore.ShouldBeGreaterThanOrEqualTo(0);
        fake.Calls[restore].Stdin!.ShouldContain(Convert.ToBase64String("Old-pw"u8.ToArray()));
        rollback.ShouldBeGreaterThan(restore);
        fake.Calls.ShouldContain(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/pg", "-n", "test-pg" }));
    }

    [Fact]
    public async Task Restore_InALaterProcess_FailsWhenTheCopyIsGone_RatherThanRestoreNothing()
    {
        var fake = Helm().When(["status", "pg"], Ok(Status(4)));
        var snapshot = new ServiceSnapshot
        {
            ServiceName = "pg", Existed = true, Revision = "3",
            Data = { ["namespace"] = "test-pg", ["secretBackup"] = "pg-secrets-rollback-g9" }
        };

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Target(fake).RestoreAsync(OutOfBandConfig(), snapshot, Ct));

        error.Message.ShouldContain("pg-secrets-rollback-g9 is gone");
        fake.Calls.ShouldNotContain(c => c.FileName == "helm" && c.Args.Contains("rollback"));
    }

    [Theory]
    [InlineData("9", true)]
    [InlineData("7", false)]
    public async Task Restore_RestartsThePods_WhenTheRollbackPutTheInlineSecretBack(string versionAfter, bool restarts)
    {
        // The Inline Secret is in the chart, so helm rollback restores it; but the pod template can be the
        // same in both revisions, with the restartedAt annotation the apply added kept, so no pod restarts.
        var rolledBack = false;
        var fake = Helm()
            .When(["status", "api"], Ok(Status(4)))
            .When(["get", "deployment", "api"], Ok(Deployment(9)))
            .When(c => c.FileName == "helm" && c.Args.Contains("rollback"), _ =>
            {
                rolledBack = true;
                return Ok();
            })
            .When(c => c.Args.Contains("api-secrets") && c.Args.Contains("jsonpath={.metadata.resourceVersion}"),
                _ => Ok(rolledBack ? versionAfter : "7"));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct);

        var rollback = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("rollback"));
        var restart = fake.Calls.FindIndex(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/api", "-n", "test-api" }));
        rollback.ShouldBeGreaterThanOrEqualTo(0);
        if (restarts)
        {
            restart.ShouldBeGreaterThan(rollback);
        }
        else
        {
            restart.ShouldBe(-1);
        }
    }

    [Theory]
    [InlineData("api:v2", "api:v1", false)] // the rollback replaces the pods: they read the restored Secret
    [InlineData("api:v1", "api:v1", true)]  // same template: only a restart brings the restored values
    public async Task Restore_RestartsThePodsOnce_NotWhenTheRollbackReplacesThemAlready(
        string imageBefore, string imageAfter, bool restarts)
    {
        var rolledBack = false;
        var fake = Helm()
            .When(["status", "api"], Ok(Status(4)))
            .When(c => c.FileName == "helm" && c.Args.Contains("rollback"), _ =>
            {
                rolledBack = true;
                return Ok();
            })
            .When(c => c.Args.Contains("deployment") && c.Args.Contains("api"),
                _ => Ok(WithTemplate(rolledBack ? imageAfter : imageBefore, rolledBack ? 10 : 9)))
            .When(c => c.Args.Contains("api-secrets") && c.Args.Contains("jsonpath={.metadata.resourceVersion}"),
                _ => Ok(rolledBack ? "9" : "7"));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        var generation = await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct);

        fake.Calls.Any(c => c.Args.Contains("restart")).ShouldBe(restarts);
        generation.ShouldBe("10");

        static string WithTemplate(string image, long generation)
            => "{\"metadata\":{\"name\":\"api\",\"generation\":" + generation + "},\"spec\":{\"replicas\":1,\"template\":{\"spec\":" +
               "{\"containers\":[{\"name\":\"api\",\"image\":\"" + image + "\"}]}}},\"status\":{}}";
    }

    [Fact]
    public async Task Restore_WithoutASecret_RestartsNothing()
    {
        var fake = Helm()
            .When(["status", "api"], Ok(Status(4)))
            .When(["get", "deployment", "api"], Ok(Deployment(9)));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("restart"));
    }

    [Fact]
    public async Task Restore_IsANoOp_WhenTheReleaseIsAlreadyAtTheRevision()
    {
        var fake = Helm()
            .When(["status", "api"], Ok(Status(3)))
            .When(["get", "deployment", "api"], Ok(Deployment(5)));
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        (await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct)).ShouldBe("5");

        fake.Calls.ShouldNotContain(c => c.Args.Contains("rollback"));
    }

    [Fact]
    public async Task Restore_OfAServiceThisRolloutCreated_UninstallsIt()
    {
        var fake = Helm();
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = false, Data = { ["namespace"] = "test-api" } };

        var revision = await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct);

        revision.ShouldBeNull();
        HelmCall(fake, "uninstall").Args.ToList().ShouldBe(["uninstall", "api", "--namespace", "test-api"]);
    }

    [Fact]
    public async Task TheHealthGate_RollsBackItself_RatherThanWaitingForHelm()
        => (await Target(Helm()).HasNativeRollbackAsync(Fixtures.Config(), TestContext.Current.CancellationToken)).ShouldBeFalse();

    [Fact]
    public async Task Rollouts_AreUnavailable_WithoutKubectl()
    {
        var fake = Helm();
        fake.Missing.Add("kubectl");

        (await Target(fake).GetUnavailableReasonAsync(Fixtures.Config(), Ct))!.ShouldContain("kubectl");
    }

    // ── destroy ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Delete_UninstallsTheRelease_ThenDeletesItsNamespace()
    {
        var fake = Cluster(("api", "test-api"));

        await Target(fake).DeleteServiceAsync(Fixtures.Config(), "api", new DeleteOptions(), Ct);

        var uninstall = fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("uninstall"));
        var deleteNs = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Args.Contains("delete") && c.Args.Contains("test-api"));
        uninstall.ShouldBeGreaterThanOrEqualTo(0);
        deleteNs.ShouldBeGreaterThanOrEqualTo(0);
        uninstall.ShouldBeLessThan(deleteNs);
    }

    [Fact]
    public async Task Delete_LeavesANamespaceWithoutDeployifysLabelAlone()
    {
        var fake = Cluster(("worker", "test-worker"));

        await Target(fake).DeleteServiceAsync(Fixtures.Config(), "api", new DeleteOptions(), Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("uninstall") || c.Args.Contains("delete"));
    }

    [Fact]
    public async Task Delete_OfAReleaseThatIsAlreadyGone_StillDeletesTheNamespace()
    {
        var fake = Cluster(("api", "test-api"))
            .When(["uninstall", "api"], new ProcessResult(1, "", "Error: uninstall: Release not loaded: api: release: not found"));

        await Target(fake).DeleteServiceAsync(Fixtures.Config(), "api", new DeleteOptions(), Ct);

        fake.Calls.ShouldContain(c => c.FileName == "kubectl" && c.Args.Contains("delete") && c.Args.Contains("test-api"));
    }

    [Fact]
    public async Task ListManaged_IsTheLabelledNamespaces_AsOnKubernetes()
    {
        var managed = await Target(Cluster(("api", "test-api"), ("x", "other"))).ListManagedAsync(Fixtures.Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }

    // ── the rest ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Explain_NamesTheReleaseAndChart()
    {
        var api = (await Target(Helm()).ExplainAsync(Fixtures.Manifest(), Fixtures.Config(), TestContext.Current.CancellationToken)).Single(e => e.Name == "api");

        api.AdditionalInfo["release"].ShouldBe("test-api/api");
        api.AdditionalInfo["chart"].ShouldBe("helm/api");
    }

    [Fact]
    public void SecretBackends_AreTheKubernetesTargets()
        => Target(Helm()).SupportedSecretBackends
            .ShouldBe([SecretBackendType.KubernetesSecret, SecretBackendType.Vault, SecretBackendType.KeyVault]);

    [Fact]
    public void ReleaseList_IsParsed_WithItsStringRevisions()
    {
        var releases = HelmRunner.ParseList("""[{"name":"api","namespace":"test-api","revision":"12","status":"failed"}]""");

        releases.ShouldBe([new HelmRelease("api", "test-api", 12, "failed")]);
    }

    [Fact]
    public void TheTarget_IsHelm()
        => Target(Helm()).TargetType.ShouldBe(DeploymentTargetType.Helm);

    [Fact]
    public async Task TheFirstAutoscaledUpgrade_PutsThePodsBack_ThatHelmTookAway()
    {
        static string Pods(int replicas) => "{\"metadata\":{\"name\":\"api\",\"generation\":7},\"spec\":{\"replicas\":" + replicas + ",\"template\":{}},\"status\":{}}";
        var fake = Helm();
        // Without spec.replicas in the new chart, Helm's merge removes it, and the cluster fills in 1.
        fake.When(c => c.FileName == "kubectl" && c.Args.Contains("get") && c.Args.Contains("deployment"),
            _ => Ok(Pods(fake.Calls.Any(c => c.FileName == "helm" && c.Args.Contains("upgrade")) ? 1 : 5)));
        using var dir = new TempDir();
        var target = Target(fake);
        var config = Fixtures.Config().WithAutoscaling("api");
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(Fixtures.Manifest(), config, dir.Path, "api", Ct);

        fake.Single("scale", "deployment/api").Args.ShouldContain("--replicas=5");
        applied.Revision!.ShouldStartWith("7@");
    }
}
