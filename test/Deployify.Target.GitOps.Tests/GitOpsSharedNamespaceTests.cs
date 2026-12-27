using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// kubernetes.namespace with Argo CD and Flux: every service's objects in one namespace that already
/// exists, with one Application or Kustomization per service, still named <c>{prefix}-{service}</c>.
/// </summary>
public sealed class GitOpsSharedNamespaceTests
{
    private const string Ns = "team";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentConfig Config(DeploymentTargetType type, string checkout, string prefix = "test")
    {
        var config = Fixtures.Config(type, checkout);
        config.TargetConfig["kubernetes"] = Fixtures.Element(new { namespacePrefix = prefix, @namespace = Ns, context = "prod" });
        return config;
    }

    private static GitOpsDeploymentTarget Target(bool argo, FakeProcessRunner fake) => argo ? Fixtures.Argo(fake) : Fixtures.Flux(fake);

    private static FakeProcessRunner ClaimedBy(string owner) => Fixtures.Tools()
        .When(s => s.FileName == "kubectl" && s.Args.Contains("get") && s.Args.Contains("configmap") &&
                   s.Args.Contains(KubernetesSharedNamespace.MarkerName),
            _ => new ProcessResult(0, $$$"""{"data":{"environment":"{{{owner}}}"}}""", ""));

    /// <summary>Calls that would need rights outside the namespace, or change a Namespace.</summary>
    private static bool TouchesANamespace(ProcessSpec c)
        => c.Args.Any(a => a.Split(',').Contains("namespaces") || a == "namespace" || a == "--all-namespaces") ||
           c.Stdin?.Contains("\"kind\":\"Namespace\"") == true || c.Stdin?.Contains("kind: Namespace") == true;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryService_GoesIntoTheNamespace_RegisteredUnderANameOfItsOwn(bool argo)
    {
        using var dir = new TempDir();
        var config = Config(argo ? DeploymentTargetType.ArgoCd : DeploymentTargetType.Flux, dir.File("checkout"));

        await Target(argo, Fixtures.Tools()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var tree = GitOpsTree.TreeDirectory(dir.Path);
        foreach (var service in new[] { "api", "worker" })
        {
            File.Exists(Path.Combine(tree, service, "namespace.yaml")).ShouldBeFalse();
            var deployment = File.ReadAllText(Path.Combine(tree, service, "deployment.yaml"));
            deployment.ShouldContain($"namespace: {Ns}\n");
            deployment.ShouldContain($"{KubernetesSharedNamespace.EnvironmentLabel}: test");
            File.ReadAllText(GitOpsTree.RegistrationFile(tree, service)).ShouldContain($"name: test-{service}\n");
        }

        if (argo)
        {
            File.ReadAllText(GitOpsTree.RegistrationFile(tree, "api")).ShouldContain($"  destination:\n    server: \"https://kubernetes.default.svc\"\n    namespace: {Ns}\n");
        }
    }

    [Fact]
    public async Task ARegistrationNameTooLong_Fails_EvenThoughNoNamespaceIsNamedSo()
    {
        using var dir = new TempDir();
        var config = Config(DeploymentTargetType.ArgoCd, dir.File("checkout"), prefix: new string('p', 60));

        var ex = await Should.ThrowAsync<System.InvalidOperationException>(() =>
            Fixtures.Argo(Fixtures.Tools()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct));

        ex.Message.ShouldContain("would be registered as");
        ex.Message.ShouldContain("Shorten kubernetes.namespacePrefix");
    }

    [Fact]
    public async Task Apply_ClaimsTheNamespace_AndNeverCreatesOrLabelsOne()
    {
        var fake = Fixtures.Tools();
        using var dir = new TempDir();
        var config = Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        var claim = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Stdin?.Contains(KubernetesSharedNamespace.MarkerName) == true);
        claim.ShouldBeGreaterThanOrEqualTo(0);
        claim.ShouldBeLessThan(fake.Calls.FindIndex(c => c.FileName == "git" && c.Args.Contains("commit")));
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && TouchesANamespace(c));
    }

    [Fact]
    public async Task Apply_InAnotherEnvironmentsNamespace_IsRefused_BeforeAnythingIsCommitted()
    {
        var fake = ClaimedBy("production");
        using var dir = new TempDir();
        var config = Config(DeploymentTargetType.ArgoCd, dir.File("checkout"));
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("belongs to environment 'production'"));
        fake.Calls.ShouldNotContain(c => c.FileName == "git" && c.Args.Contains("commit"));
    }

    [Fact]
    public async Task DeleteService_AfterTheApplication_DeletesWhatDeployifyWroteBesideIt_NotTheNamespace()
    {
        var fake = ClaimedBy("test");
        using var dir = new TempDir();
        var checkout = dir.File("checkout");
        var config = Config(DeploymentTargetType.ArgoCd, checkout);
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        Directory.CreateDirectory(Path.Combine(checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(dir.Path), Path.Combine(checkout, "deployify", "test"), ["api", "worker"], Ct);

        await target.DeleteServiceAsync(config, "worker", new DeleteOptions(), Ct);

        var application = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Args.Contains("delete") && c.Args.Contains(ArgoCdManifests.Resource));
        fake.Calls[application].Args.ShouldContain("test-worker");
        var secret = fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Args.Contains("delete") &&
                                               c.Args.Contains("app.kubernetes.io/managed-by=deployify,app=worker"));
        secret.ShouldBeGreaterThan(application);
        fake.Calls[secret].Args.ShouldContain(Ns);
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && TouchesANamespace(c));
    }

    [Fact]
    public async Task Destroy_GivesTheNamespaceUp_OnceNothingOfTheEnvironmentIsLeft()
    {
        var fake = ClaimedBy("test");
        using var dir = new TempDir();
        var config = Config(DeploymentTargetType.Flux, dir.File("checkout"));

        var removed = await Fixtures.Flux(fake).DestroyEnvironmentAsync(config, new DeleteOptions(), Ct);

        removed.ShouldContain(r => r.Contains($"the claim on namespace {Ns}"));
        fake.Calls.ShouldContain(c => c.FileName == "kubectl" && c.Args.Contains("delete") && c.Args.Contains(KubernetesSharedNamespace.MarkerName));
    }
}
