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
    [InlineData("https://deploy:s3cret-t0ken@git.example.com/config.git")]
    [InlineData("https://x-access-token:s3cret-t0ken@github.com/acme/config.git")]
    [InlineData("ssh://git:s3cret-t0ken@git.example.com/config.git")]
    public async Task AUrlWithAPassword_IsRefused_WithoutRepeatingIt(string repoUrl)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Runner().SyncAsync(repoUrl, "main", Ct));

        ex.Message.ShouldContain("holds a password or token");
        ex.Message.ShouldNotContain("s3cret-t0ken");
        ex.Message.ShouldContain("***");
        _git.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("https://git.example.com/acme/config.git")]
    [InlineData("https://deploy@git.example.com/acme/config.git")] // the password comes from the credential helper
    [InlineData("git@github.com:acme/config.git")]
    [InlineData("ssh://git@github.com/acme/config.git")]
    public void UrlsWithoutAPassword_AreFine(string repoUrl)
    {
        GitRunner.CheckRepoUrl(repoUrl).ShouldBe(repoUrl);
        GitRunner.Redact(repoUrl).ShouldBe(repoUrl);
    }

    [Fact]
    public async Task NothingIsGenerated_FromAUrlWithAPassword()
    {
        var config = Fixtures.Config(Deployify.Core.Models.DeploymentTargetType.Flux, _dir.File("checkout"),
            gitops: new { repoUrl = "https://deploy:s3cret-t0ken@git.example.com/config.git", checkoutDirectory = _dir.File("checkout") });

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Fixtures.Flux(_git).GenerateAsync(Fixtures.Manifest(), config, _dir.Path, Ct));

        ex.Message.ShouldNotContain("s3cret-t0ken");
        System.IO.Directory.Exists(GitOpsTree.TreeDirectory(_dir.Path)).ShouldBeFalse(); // no GitRepository holding it
        var ping = await Fixtures.Flux(Fixtures.Tools()).PingAsync(config, Ct);
        ping.Ok.ShouldBeFalse();
        ping.Error!.ShouldContain("holds a password or token");
    }

    [Fact]
    public async Task AnEqualLengthChange_ThatGitsFileStatsMiss_IsStillCommitted()
    {
        // What happened in a quick second deploy: the new deployment.yaml (v1.0.0 -> v2.0.0, the
        // same length) landed on the inode the deleted folder freed, in the same second, so its
        // size and times matched what git's index recorded and git took it for unchanged. Here git
        // is told to look at size and mtime only, and the mtime is put back, to make that certain.
        var repo = _dir.File("repo");
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(repo, "deployify", "prod", "api"));
        RunGit(repo, "init", "--quiet", "--initial-branch=main");
        RunGit(repo, "config", "core.checkStat", "minimal");
        RunGit(repo, "config", "core.trustctime", "false");
        var file = System.IO.Path.Combine(repo, "deployify", "prod", "api", "deployment.yaml");
        await System.IO.File.WriteAllTextAsync(file, "image: app:v1.0.0\n", Ct);
        var git = new GitRunner(repo, NullLogger.Instance);
        (await git.CommitAsync("deployify/prod", "first", "t", "t@example.com", Ct)).ShouldNotBeNull();
        System.IO.File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc));
        RunGit(repo, "update-index", "--refresh");
        var stamp = System.IO.File.GetLastWriteTimeUtc(file);

        await System.IO.File.WriteAllTextAsync(file, "image: app:v2.0.0\n", Ct);
        System.IO.File.SetLastWriteTimeUtc(file, stamp);

        var commit = await git.CommitAsync("deployify/prod", "second", "t", "t@example.com", Ct);

        commit.ShouldNotBeNull();
        RunGit(repo, "show", "HEAD:deployify/prod/api/deployment.yaml").ShouldContain("v2.0.0");
    }

    // ── a commit made with push off ──────────────────────────────────────────

    /// <summary>A bare remote with one commit on main, and Deployify's clone of it.</summary>
    private async Task<(string Remote, GitRunner Git)> RemoteWithACommitAsync()
    {
        var remote = _dir.File("remote.git");
        RunGit(_dir.Path, "init", "--quiet", "--bare", "--initial-branch=main", remote);
        var git = new GitRunner(_dir.File("clone"), NullLogger.Instance);
        await git.SyncAsync(remote, "main", Ct);
        await WriteAsync(git, "deployify/prod/api/deployment.yaml", "image: app:v1\n");
        await git.CommitAsync("deployify/prod", "first", "t", "t@example.com", Ct);
        await git.PushAsync("main", Ct);
        return (remote, git);
    }

    private async Task<string> CommitWithoutPushingAsync(GitRunner git, string image)
    {
        await WriteAsync(git, "deployify/prod/api/deployment.yaml", $"image: app:{image}\n");
        var commit = (await git.CommitAsync("deployify/prod", "second", "t", "t@example.com", Ct))!;
        await git.MarkUnpushedAsync(commit, "main", "deployify/prod", Ct);
        return commit;
    }

    private Task WriteAsync(GitRunner git, string path, string content)
    {
        var file = System.IO.Path.Combine(git.CheckoutDirectory, path);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        return System.IO.File.WriteAllTextAsync(file, content, Ct);
    }

    [Fact]
    public async Task AnUnpushedCommit_IsKept_UntilTheRemoteHasIt_OnAnyBranch()
    {
        var (remote, git) = await RemoteWithACommitAsync();
        var commit = await CommitWithoutPushingAsync(git, "v2");

        // A plan or a second apply would reset the clone to the remote: it stops instead.
        var ex = await Should.ThrowAsync<UnpushedCommitException>(() => git.SyncAsync(remote, "main", Ct));
        ex.Message.ShouldContain(commit[..7]);
        ex.Message.ShouldContain(git.UnpushedFile);
        RunGit(git.CheckoutDirectory, "rev-parse", "HEAD").Trim().ShouldBe(commit);

        // The pipeline pushes it to a branch for a pull request.
        RunGit(git.CheckoutDirectory, "push", "--quiet", "origin", $"{commit}:refs/heads/deployify-prod");

        await git.SyncAsync(remote, "main", Ct);
        System.IO.File.Exists(git.UnpushedFile).ShouldBeFalse();
        RunGit(git.CheckoutDirectory, "rev-parse", "HEAD").Trim().ShouldNotBe(commit); // back on main, as the remote has it
    }

    [Fact]
    public async Task AnUnpushedCommit_IsLetGo_OnceTheBranchHasTheSameFolder_AsASquashMergeLeavesIt()
    {
        var (remote, git) = await RemoteWithACommitAsync();
        await CommitWithoutPushingAsync(git, "v2");

        // Someone else lands the same change on main as a commit of their own.
        var other = _dir.File("other");
        RunGit(_dir.Path, "clone", "--quiet", remote, other);
        System.IO.File.WriteAllText(System.IO.Path.Combine(other, "deployify", "prod", "api", "deployment.yaml"), "image: app:v2\n");
        RunGit(other, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "--quiet", "-am", "squashed");
        RunGit(other, "push", "--quiet", "origin", "main");

        await git.SyncAsync(remote, "main", Ct);

        System.IO.File.Exists(git.UnpushedFile).ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnpushedCommit_ThatTheCloneNoLongerHas_IsForgotten()
    {
        var (remote, git) = await RemoteWithACommitAsync();
        await git.MarkUnpushedAsync("0123456789abcdef0123456789abcdef01234567", "main", "deployify/prod", Ct);

        await git.SyncAsync(remote, "main", Ct);

        System.IO.File.Exists(git.UnpushedFile).ShouldBeFalse();
    }

    [Fact]
    public async Task ANewBranch_IsStarted_EvenWhenAnotherBranchEndsInItsName()
    {
        // git ls-remote "deploy" also lists release/deploy: that isn't the branch, which doesn't exist yet.
        var (remote, git) = await RemoteWithACommitAsync();
        RunGit(git.CheckoutDirectory, "push", "--quiet", "origin", "HEAD:refs/heads/release/deploy");

        (await git.SyncAsync(remote, "deploy", Ct)).ShouldBeFalse();

        await WriteAsync(git, "deployify/prod/api/deployment.yaml", "image: app:v1\n");
        var commit = await git.CommitAsync("deployify/prod", "first on deploy", "t", "t@example.com", Ct);
        await git.PushAsync("deploy", Ct);
        RunGit(_dir.Path, "--git-dir", remote, "rev-parse", "deploy").Trim().ShouldBe(commit);
        (await git.SyncAsync(remote, "deploy", Ct)).ShouldBeTrue();
    }

    private static string RunGit(string directory, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(psi)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {process.StandardError.ReadToEnd()}");
        return output;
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
