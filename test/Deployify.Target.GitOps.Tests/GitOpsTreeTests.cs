using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>What generate writes for Argo CD and Flux: the same service folders, different registrations.</summary>
public sealed class GitOpsTreeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AFolderSomeoneElseCommitted_IsNeitherAServiceNorReplaced()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        await Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        var environment = dir.File("checkout", "deployify", "test");
        Directory.CreateDirectory(Path.Combine(environment, "monitoring"));
        File.WriteAllText(Path.Combine(environment, "monitoring", "kustomization.yaml"), "resources: []\n");
        Directory.CreateDirectory(Path.Combine(environment, "api"));
        File.WriteAllText(Path.Combine(environment, "api", "kustomization.yaml"), "resources: [mine.yaml]\n");

        // A folder named like a service, but not Deployify's: apply leaves it, and says so.
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), environment, ["api", "worker"], Ct));
        ex.Message.ShouldContain("Deployify didn't write it");
        File.ReadAllText(Path.Combine(environment, "api", "kustomization.yaml")).ShouldBe("resources: [mine.yaml]\n");

        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), environment, ["worker"], Ct);

        GitOpsTree.ListServices(environment).ShouldBe(["worker"]);
        var root = File.ReadAllText(Path.Combine(environment, "kustomization.yaml"));
        root.ShouldContain("  - worker");
        root.ShouldNotContain("monitoring");
        File.Exists(Path.Combine(environment, "monitoring", "kustomization.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task Generate_WritesAFolderPerService_WithAKustomizationListingItsManifests()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));

        await Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var kustomization = dir.Read("gitops", "tree", "api", "kustomization.yaml");
        kustomization.ShouldContain("kind: Kustomization");
        kustomization.ShouldContain("  - deployment.yaml");
        kustomization.ShouldContain("  - namespace.yaml");
        File.Exists(dir.File("gitops", "tree", "api", "deployment.yaml")).ShouldBeTrue();

        var root = dir.Read("gitops", "tree", "kustomization.yaml");
        root.ShouldContain("  - api");
        root.ShouldContain("  - worker");
        root.ShouldNotContain(GitOpsTree.RegistrationFolder);
    }

    [Fact]
    public async Task ArgoCd_RegistersEachServiceAsAnApplication_PointingAtItsFolder()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"),
            controller: new { @namespace = "gitops", project = "shop", autoSync = true, selfHeal = false });

        await Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var app = dir.Read("gitops", "tree", "_registration", "api.yaml");
        app.ShouldContain("kind: Application");
        app.ShouldContain("  name: test-api");
        app.ShouldContain("  namespace: gitops");
        app.ShouldContain("resources-finalizer.argocd.argoproj.io");
        app.ShouldContain("    repoURL: \"https://git.example.com/platform/config.git\"");
        app.ShouldContain("    path: \"deployify/test/api\"");
        app.ShouldContain("    namespace: test-api");
        app.ShouldContain("      selfHeal: false");
        app.ShouldContain("  project: \"shop\"");
        File.Exists(dir.File("gitops", "tree", "_registration", GitOpsTree.EnvironmentFile)).ShouldBeFalse();
    }

    [Fact]
    public async Task ArgoCd_WithoutAutoSync_HasNoAutomatedPolicy()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"), controller: new { autoSync = false });

        await Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        dir.Read("gitops", "tree", "_registration", "api.yaml").ShouldNotContain("automated:");
    }

    [Fact]
    public async Task Flux_WritesAGitRepository_AndAKustomizationPerService()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = dir.File("checkout"), path = "/clusters/prod/", branch = "release" },
            controller: new { secretRef = "repo-auth", interval = "2m" });

        await Fixtures.Flux(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var source = dir.Read("gitops", "tree", "_registration", GitOpsTree.EnvironmentFile);
        source.ShouldContain("kind: GitRepository");
        source.ShouldContain("  name: test");
        source.ShouldContain("  namespace: flux-system");
        source.ShouldContain("    branch: \"release\"");
        source.ShouldContain("  secretRef:\n    name: repo-auth");

        var kustomization = dir.Read("gitops", "tree", "_registration", "worker.yaml");
        kustomization.ShouldContain("kind: Kustomization");
        kustomization.ShouldContain("  name: test-worker");
        kustomization.ShouldContain("  path: \"./clusters/prod/worker\"");
        kustomization.ShouldContain("  interval: \"2m\"");
        kustomization.ShouldContain("  prune: true");
        kustomization.ShouldContain("    name: test");
    }

    [Fact]
    public async Task Flux_WithAnExistingSource_WritesNoGitRepository()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"),
            controller: new { createSource = false, sourceName = "flux-system" });

        await Fixtures.Flux(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        File.Exists(dir.File("gitops", "tree", "_registration", GitOpsTree.EnvironmentFile)).ShouldBeFalse();
        dir.Read("gitops", "tree", "_registration", "api.yaml").ShouldContain("    name: flux-system");
    }

    [Fact]
    public async Task InlineSecrets_AreRefused_BecauseTheyWouldBeCommitted()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct));

        ex.Message.ShouldContain("pg");
        ex.Message.ShouldContain("secrets.backend");
    }

    [Fact]
    public async Task WithAnExternalBackend_NoSecretValueIsWritten()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.Flux, dir.File("checkout"), backend: SecretBackendType.KubernetesSecret);

        await Fixtures.Flux(new FakeProcessRunner()).GenerateAsync(Fixtures.ManifestWithSecret(), config, dir.Path, Ct);

        var files = Directory.GetFiles(dir.File("gitops", "tree"), "*", SearchOption.AllDirectories);
        files.ShouldNotBeEmpty();
        files.ShouldAllBe(f => !File.ReadAllText(f).Contains(Fixtures.Secret));
        dir.Read("gitops", "tree", "pg", "deployment.yaml").ShouldContain("pg-secrets");
    }

    [Fact]
    public async Task Generate_WithoutARepository_SaysWhatIsMissing()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, dir.File("checkout"), gitops: new { branch = "main" });

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct));

        ex.Message.ShouldContain("repoUrl");
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("clusters/../../etc")]
    [InlineData("C:/repo")]
    [InlineData("a//b")]
    public void APathOutsideTheRepository_IsRejected(string path)
    {
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, "checkout", gitops: new { repoUrl = Fixtures.RepoUrl, path });

        Should.Throw<InvalidOperationException>(() => GitOpsDeploymentTarget.RepoPath(config)).Message.ShouldContain("gitops.path");
    }

    [Fact]
    public void ThePath_DefaultsToTheEnvironment_AndIsNormalized()
    {
        GitOpsDeploymentTarget.RepoPath(Fixtures.Config(DeploymentTargetType.Flux, "checkout")).ShouldBe("deployify/test");
        GitOpsDeploymentTarget.RepoPath(Fixtures.Config(DeploymentTargetType.Flux, "checkout",
            gitops: new { repoUrl = Fixtures.RepoUrl, path = "\\clusters\\prod\\" })).ShouldBe("clusters/prod");
    }

    [Fact]
    public void Compare_IgnoresLineEndings_AndListsChangedFiles()
    {
        using var dir = new TempDir();
        Write(dir.File("tree", "api", "a.yaml"), "x: 1\ny: 2\n");
        Write(dir.File("tree", "api", "b.yaml"), "b\n");
        Write(dir.File("tree", "_registration", "api.yaml"), "app\n");
        Write(dir.File("repo", "api", "a.yaml"), "x: 1\r\ny: 2\r\n");
        Write(dir.File("repo", "api", "old.yaml"), "gone\n");
        Write(dir.File("repo", "_registration", "api.yaml"), "app\r\n");

        GitOpsTree.Compare(dir.File("tree"), dir.File("repo"), "api").ShouldBe(["b.yaml", "old.yaml"]);
    }

    [Fact]
    public void TheDefaultClone_IsInTheUsersOwnData_NotTheSharedTempFolder()
    {
        var config = Fixtures.Config(DeploymentTargetType.ArgoCd, "unused", gitops: new { repoUrl = Fixtures.RepoUrl });
        config.Name = "prod";

        var checkout = GitOpsDeploymentTarget.CheckoutDirectory(config);

        var data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(data))
        {
            checkout.ShouldStartWith(Path.Combine(data, "deployify", "gitops"));
            checkout.ShouldNotStartWith(Path.GetTempPath());
        }

        Path.GetFileName(checkout).ShouldStartWith("prod-");
        if (!OperatingSystem.IsWindows())
        {
            // Only the owner can see into it (when Deployify made it: on a developer's machine it may predate this).
            var root = GitOpsDeploymentTarget.DefaultCheckoutRoot();
            (File.GetUnixFileMode(root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)).ShouldBe(UnixFileMode.None);
        }
    }

    // ── The controller's names ───────────────────────────────────────────────

    [Theory]
    [InlineData("argocd", "namespace", "argo cd\nkind: Secret", "targetConfig.argocd.namespace")]
    [InlineData("argocd", "namespace", "-n", "targetConfig.argocd.namespace")]
    [InlineData("flux", "namespace", "Flux-System", "targetConfig.flux.namespace")]
    [InlineData("flux", "secretRef", "repo-auth\n    extra: true", "targetConfig.flux.secretRef")]
    [InlineData("flux", "sourceName", "my source", "targetConfig.flux.sourceName")]
    public async Task AControllerNameThatIsntAKubernetesName_StopsGenerate_BeforeAnyYamlIsWritten(
        string controller, string setting, string value, string named)
    {
        using var dir = new TempDir();
        var target = controller == "flux" ? DeploymentTargetType.Flux : DeploymentTargetType.ArgoCd;
        var settings = new System.Collections.Generic.Dictionary<string, object> { [setting] = value };
        var config = Fixtures.Config(target, dir.File("checkout"), controller: settings);
        IDeploymentTarget gitops = target == DeploymentTargetType.Flux
            ? Fixtures.Flux(new FakeProcessRunner())
            : Fixtures.Argo(new FakeProcessRunner());

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => gitops.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct));

        ex.Message.ShouldContain(named);
        ex.Message.ShouldContain("isn't a Kubernetes");
        Directory.Exists(GitOpsTree.TreeDirectory(dir.Path)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("argocd")]
    [InlineData("flux-system")]
    [InlineData("gitops-2")]
    public void KubernetesNames_InUse_AreFine(string name)
    {
        KubernetesNames.IsLabel(name).ShouldBeTrue();
        KubernetesNames.IsSubdomain(name).ShouldBeTrue();
        KubernetesNames.IsSubdomain("repo-auth.flux").ShouldBeTrue();
        KubernetesNames.IsLabel("repo-auth.flux").ShouldBeFalse(); // a namespace can't have dots
    }

    // ── Environments whose paths nest (deployify and deployify/staging) ───────

    /// <summary>prod at repo/deployify with service api; staging at repo/deployify/staging with service web.</summary>
    private static TempDir NestedRepository()
    {
        var dir = new TempDir();
        Write(dir.File("repo", "deployify", "kustomization.yaml"), "resources: [api]\n");
        Write(dir.File("repo", "deployify", "_registration", "api.yaml"), "app\n");
        Write(dir.File("repo", "deployify", "api", "kustomization.yaml"), "resources: []\n");
        Write(dir.File("repo", "deployify", "staging", "kustomization.yaml"), "resources: [web]\n");
        Write(dir.File("repo", "deployify", "staging", "_registration", "web.yaml"), "app\n");
        Write(dir.File("repo", "deployify", "staging", "web", "kustomization.yaml"), "resources: []\n");
        Write(dir.File("tree", "staging", "deployment.yaml"), "kind: Deployment\n");
        Write(dir.File("tree", "_registration", "staging.yaml"), "app\n");
        return dir;
    }

    [Fact]
    public async Task ANestedEnvironment_IsNeverOneOfTheOuterEnvironmentsServices()
    {
        using var dir = NestedRepository();
        var prod = dir.File("repo", "deployify");

        GitOpsTree.ListServices(prod).ShouldBe(["api"]); // not staging, so plan and prune leave it alone
        await GitOpsTree.RemoveAsync(prod, "gone", Ct);
        File.ReadAllText(Path.Combine(prod, "kustomization.yaml")).ShouldNotContain("staging");
    }

    [Fact]
    public async Task AServiceNamedLikeANestedEnvironment_IsRefused_WithNothingChanged()
    {
        using var dir = NestedRepository();
        var prod = dir.File("repo", "deployify");

        (await Should.ThrowAsync<InvalidOperationException>(() => GitOpsTree.CopyIntoAsync(dir.File("tree"), prod, ["staging"], Ct)))
            .Message.ShouldContain("holds another environment");
        (await Should.ThrowAsync<InvalidOperationException>(() => GitOpsTree.RemoveAsync(prod, "staging", Ct)))
            .Message.ShouldContain("holds another environment");

        File.Exists(Path.Combine(prod, "staging", "_registration", "web.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(prod, "_registration", "staging.yaml")).ShouldBeFalse();
    }

    [Fact]
    public void AnEnvironment_InsideAnotherEnvironmentsServiceFolder_IsRefused()
    {
        using var dir = NestedRepository();
        var repo = dir.File("repo");

        Should.Throw<InvalidOperationException>(() => GitOpsTree.CheckPlacement(repo, Path.Combine(repo, "deployify", "api")))
            .Message.ShouldContain("deployify/api, which is a service folder of the environment in deployify");
        Should.Throw<InvalidOperationException>(() => GitOpsTree.CheckPlacement(repo, Path.Combine(repo, "deployify", "api", "qa")));
        GitOpsTree.CheckPlacement(repo, Path.Combine(repo, "deployify", "staging"));  // nested in prod's folder, but not in a service
        GitOpsTree.CheckPlacement(repo, Path.Combine(repo, "deployify", "preview")); // new
        GitOpsTree.CheckPlacement(repo, Path.Combine(repo, "clusters", "prod"));     // elsewhere
    }

    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
