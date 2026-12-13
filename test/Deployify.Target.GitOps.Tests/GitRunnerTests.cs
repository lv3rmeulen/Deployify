using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.GitOps.Tests;

/// <summary>
/// The repository URL, branch and commits reach git's command line, where a value starting with
/// '-' is an option: they are checked before any git command runs.
/// </summary>
public sealed class GitRunnerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _dir = new();
    private readonly FakeProcessRunner _git = new();

    public void Dispose() => _dir.Dispose();

    private GitRunner Runner() => new(_dir.File("checkout"), NullLogger.Instance, _git);

    [Theory]
    [InlineData("--upload-pack=touch /tmp/pwned")]
    [InlineData("-c core.sshCommand=evil")]
    [InlineData("")]
    [InlineData("https://git.example.com/a.git\nhttps://evil")]
    public async Task ARepoUrlGitWouldReadAsAnOption_IsRefused_BeforeGitRuns(string repoUrl)
    {
        (await Should.ThrowAsync<InvalidOperationException>(() => Runner().SyncAsync(repoUrl, "main", Ct)))
            .Message.ShouldContain("targetConfig.gitops.repoUrl");
        await Should.ThrowAsync<InvalidOperationException>(() => Runner().CanReadAsync(repoUrl, Ct));
        _git.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("-b")]
    [InlineData("--orphan")]
    [InlineData("main branch")]
    [InlineData("main..dev")]
    [InlineData("feature:main")]
    [InlineData("release.lock")]
    [InlineData("")]
    public async Task ABranchGitWouldReject_OrReadAsAnOption_IsRefused(string branch)
    {
        (await Should.ThrowAsync<InvalidOperationException>(() => Runner().SyncAsync("https://git.example.com/a.git", branch, Ct)))
            .Message.ShouldContain("targetConfig.gitops.branch");
        await Should.ThrowAsync<InvalidOperationException>(() => Runner().PushAsync(branch, Ct));
        _git.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("main")]
    [InlineData("deploy/prod")]
    [InlineData("release-2026.12")]
    public void BranchNamesInUse_AreFine(string branch) => GitRunner.CheckBranch(branch).ShouldBe(branch);

    [Fact]
    public async Task AUrlStartingLikeAnOption_CantSlipThroughClone_EitherWay()
    {
        await Runner().SyncAsync("https://git.example.com/a.git", "main", Ct);

        _git.Single("clone").Args.ShouldContain("--"); // the URL comes after '--'
    }

    [Theory]
    [InlineData("--output=/tmp/x")]
    [InlineData("main")]
    [InlineData("HEAD~1")]
    public async Task ACommitThatIsntAnId_IsNeverPassedToGit(string commit)
    {
        (await Runner().IsAncestorAsync(commit, "0123456789abcdef0123456789abcdef01234567", Ct)).ShouldBeFalse();
        (await Runner().IsAncestorAsync("0123456789abcdef0123456789abcdef01234567", commit, Ct)).ShouldBeFalse();
        await Should.ThrowAsync<InvalidOperationException>(() => Runner().RestorePathsAsync(commit, ["deployify/prod/api"], Ct));
        _git.Calls.ShouldBeEmpty();
    }
}
