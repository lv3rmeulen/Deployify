using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// An environment folder in the config repository belongs to one environment. A PR environment that
/// inherited its base's <c>gitops.path</c> would otherwise replace the base's services (which the base's
/// Applications then deploy and prune) and, when destroyed, remove them.
/// </summary>
public sealed class GitOpsOwnershipTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private string Checkout => _dir.File("checkout");

    private string Environment => Path.Combine(Checkout, "deployify", "test");

    /// <summary>The base environment "test" (prefix "test"), with the explicit path a PR environment inherits.</summary>
    private EnvironmentConfig Base(DeploymentTargetType? target = null)
        => Fixtures.Config(target ?? DeploymentTargetType.ArgoCd, Checkout, gitops: new { repoUrl = Fixtures.RepoUrl, checkoutDirectory = Checkout, path = "deployify/test" });

    /// <summary>A PR environment that kept the base's path but has a namespace prefix of its own.</summary>
    private EnvironmentConfig PullRequest(DeploymentTargetType? target = null)
    {
        var config = Base(target);
        config.Name = "pr-1";
        config.Extends = "test";
        config.TargetConfig["kubernetes"] = Fixtures.Element(new { namespacePrefix = "pr-1-test", context = "prod" });
        return config;
    }

    /// <summary>The base's services as committed by a release that didn't write the owner file yet.</summary>
    private async Task CommitBaseWithoutOwnerAsync()
    {
        var baseOutput = _dir.File("base-output");
        await Fixtures.Argo(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), Base(), baseOutput, Ct);
        Directory.CreateDirectory(Path.Combine(Checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(baseOutput), Environment, ["api", "worker"], Ct);
    }

    private string Owner => Path.Combine(Environment, GitOpsTree.RegistrationFolder, GitOpsTree.OwnerFile);

    private static bool Committed(FakeProcessRunner fake)
        => fake.Calls.Any(c => c.FileName == "git" && (c.Args.Contains("commit") || c.Args.Contains("push")));

    [Fact]
    public async Task Apply_ClaimsTheFolder_ForTheEnvironment()
    {
        var fake = Fixtures.Tools();
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), Base(), _dir.Path, Ct);

        (await target.ApplyAsync(Fixtures.Manifest(), Base(), _dir.Path, Ct)).ShouldAllBe(r => r.Success);

        File.ReadAllText(Owner).ShouldBe("test\n");
    }

    [Fact]
    public async Task Apply_ClaimsAFolderAnEarlierReleaseWrote_WhenItsRegistrationsAreTheEnvironments()
    {
        await CommitBaseWithoutOwnerAsync();
        var fake = Fixtures.Tools();
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), Base(), _dir.Path, Ct);

        (await target.ApplyAsync(Fixtures.Manifest(), Base(), _dir.Path, Ct)).ShouldAllBe(r => r.Success);

        File.ReadAllText(Owner).ShouldBe("test\n");
    }

    [Fact]
    public async Task Apply_RefusesAFolderAnotherEnvironmentOwns_AndChangesNothing()
    {
        await CommitBaseWithoutOwnerAsync();
        await GitOpsTree.ClaimAsync(Environment, "test", Ct);
        var before = File.ReadAllText(GitOpsTree.RegistrationFile(Environment, "api"));
        var fake = Fixtures.Tools();
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), PullRequest(), _dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), PullRequest(), _dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("belongs to environment 'test', not 'pr-1'"));
        Committed(fake).ShouldBeFalse();
        File.ReadAllText(GitOpsTree.RegistrationFile(Environment, "api")).ShouldBe(before);
        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && c.Args.Contains("apply"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_RefusesAFolderAnEarlierReleaseWrote_ForAnotherEnvironment(bool flux)
    {
        var type = flux ? DeploymentTargetType.Flux : DeploymentTargetType.ArgoCd;
        // The base's Applications register api as test-api; the PR environment would name it pr-1-test-api.
        var baseOutput = _dir.File("base-output");
        IDeploymentTarget baseTarget = flux ? Fixtures.Flux(new FakeProcessRunner()) : Fixtures.Argo(new FakeProcessRunner());
        await baseTarget.GenerateAsync(Fixtures.Manifest(), Base(type), baseOutput, Ct);
        Directory.CreateDirectory(Path.Combine(Checkout, ".git"));
        await GitOpsTree.CopyIntoAsync(GitOpsTree.TreeDirectory(baseOutput), Environment, ["api", "worker"], Ct);

        var fake = Fixtures.Tools();
        IDeploymentTarget target = flux ? Fixtures.Flux(fake) : Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), PullRequest(type), _dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), PullRequest(type), _dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("registers api as test-api") && r.Error.Contains("pr-1-test-api"));
        Committed(fake).ShouldBeFalse();
        File.Exists(Owner).ShouldBeFalse();
    }

    [Fact]
    public async Task ARolloutsApply_RefusesAFolderAnotherEnvironmentOwns()
    {
        await CommitBaseWithoutOwnerAsync();
        await GitOpsTree.ClaimAsync(Environment, "test", Ct);
        var fake = Fixtures.Tools();
        var target = Fixtures.Argo(fake);
        await target.GenerateAsync(Fixtures.Manifest(), PullRequest(), _dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(Fixtures.Manifest(), PullRequest(), _dir.Path, "api", Ct);

        applied.Success.ShouldBeFalse();
        applied.Error!.ShouldContain("belongs to environment 'test'");
        Committed(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task Plan_SaysWhoseTheFolderIs_InsteadOfPlanningOverIt()
    {
        await CommitBaseWithoutOwnerAsync();
        await GitOpsTree.ClaimAsync(Environment, "test", Ct);

        var diff = await Fixtures.Argo(Fixtures.Tools()).DiffAsync(Fixtures.Manifest(), PullRequest(), _dir.Path, Ct);

        diff.Select(d => d.ServiceName).ShouldBe(["api", "worker"], ignoreOrder: true);
        diff.ShouldAllBe(d => d.Kind == DiffKind.Unknown && d.Reason!.Contains("belongs to environment 'test'"));
    }

    [Fact]
    public async Task Destroy_IsRefused_BeforeTheControllersObjectIsDeleted()
    {
        // Deleting pr-1-test-api, which synced the base's folder, would delete what it deployed from there.
        await CommitBaseWithoutOwnerAsync();
        await GitOpsTree.ClaimAsync(Environment, "test", Ct);
        var fake = Fixtures.Tools();
        var target = Fixtures.Argo(fake);

        (await Should.ThrowAsync<InvalidOperationException>(target.ListManagedAsync(PullRequest(), Ct)))
            .Message.ShouldContain("belongs to environment 'test'");
        (await Should.ThrowAsync<InvalidOperationException>(target.DeleteServiceAsync(PullRequest(), "api", new DeleteOptions(), Ct)))
            .Message.ShouldContain("belongs to environment 'test'");

        fake.Calls.ShouldNotContain(c => c.FileName == "kubectl" && c.Args.Contains("delete"));
        Directory.Exists(Path.Combine(Environment, "api")).ShouldBeTrue();
        Committed(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task Destroy_InTheEnvironmentsOwnFolder_StillRemovesTheService()
    {
        await CommitBaseWithoutOwnerAsync();
        await GitOpsTree.ClaimAsync(Environment, "test", Ct);
        var fake = Fixtures.Tools();

        await Fixtures.Argo(fake).DeleteServiceAsync(Base(), "worker", new DeleteOptions(), Ct);

        fake.Calls.ShouldContain(c => c.FileName == "kubectl" && c.Args.Contains("delete") && c.Args.Contains("test-worker"));
        Directory.Exists(Path.Combine(Environment, "worker")).ShouldBeFalse();
        File.Exists(Owner).ShouldBeTrue();
    }
}
