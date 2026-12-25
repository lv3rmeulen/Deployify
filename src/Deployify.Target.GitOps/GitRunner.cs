using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.GitOps;

/// <summary>
/// Wraps the git CLI for Deployify's own clone of the config repository. Credentials come from
/// the user's git setup (credential helper, SSH agent); git is never allowed to prompt.
/// </summary>
public sealed class GitRunner(string checkoutDirectory, ILogger logger, IProcessRunner? runner = null)
{
    private static readonly IReadOnlyDictionary<string, string?> s_env = new Dictionary<string, string?>
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never"
    };

    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    public string CheckoutDirectory { get; } = checkoutDirectory;

    /// <summary>How long <see cref="LockAsync"/> waits for another run to finish with the clone.</summary>
    internal TimeSpan LockTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The file <see cref="LockAsync"/> holds: next to the clone, since <c>git clean</c> empties it.</summary>
    public string LockFile => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(CheckoutDirectory)) + ".lock";

    /// <summary>
    /// Takes the clone for this run until the result is disposed, waiting while another run (or
    /// another command in this one) has it. Every sequence that syncs the clone and then reads,
    /// changes, commits or pushes it holds this throughout: a sync resets and cleans the working
    /// tree, so one by plan or drift in the middle of an apply would throw the apply's changes
    /// away and leave it nothing to commit. The operating system releases the lock if the
    /// process dies; the file itself stays, so two runs never lock different files of the same name.
    /// </summary>
    public async Task<IAsyncDisposable> LockAsync(CancellationToken ct = default)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LockFile)!);
        var deadline = DateTime.UtcNow + LockTimeout;
        var waiting = false;
        while (true)
        {
            try
            {
                return new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                if (!waiting)
                {
                    waiting = true;
                    logger.LogInformation("[git] Waiting for another Deployify run to finish with {Checkout}.", CheckoutDirectory);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Another Deployify run has been using the GitOps clone {CheckoutDirectory} for over " +
                    $"{LockTimeout.TotalMinutes:0} minutes ({LockFile} is locked). Try again once it has finished.", ex);
            }
        }
    }

    /// <summary>
    /// File next to the clone naming a commit made with <c>gitops.push</c> off: its id, branch and
    /// the environment's folder, one per line. Next to the clone, like <see cref="LockFile"/>.
    /// </summary>
    public string UnpushedFile => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(CheckoutDirectory)) + ".unpushed";

    /// <summary>
    /// Remembers <paramref name="commit"/>, made in the clone but not pushed, so that
    /// <see cref="SyncAsync"/> doesn't reset it away before someone pushes it.
    /// </summary>
    public Task MarkUnpushedAsync(string commit, string branch, string path, CancellationToken ct = default)
        => File.WriteAllTextAsync(UnpushedFile, $"{commit}\n{branch}\n{path}\n", ct);

    /// <summary>
    /// Throws when the clone holds a commit made with push off (<see cref="MarkUnpushedAsync"/>) that
    /// the remote doesn't have yet: resetting the clone to the remote would throw it away. The remote
    /// has it once a branch there contains it (it was pushed, to the branch or to one for a pull
    /// request) or once the branch holds the same folder (a squash merge). Called after a fetch.
    /// </summary>
    private async Task KeepUnpushedAsync(string repoUrl, CancellationToken ct)
    {
        if (!File.Exists(UnpushedFile))
        {
            return;
        }

        var lines = (await File.ReadAllTextAsync(UnpushedFile, ct)).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var commit = lines.ElementAtOrDefault(0);
        var branch = lines.ElementAtOrDefault(1);
        var path = lines.ElementAtOrDefault(2);

        // Gone with the clone it was made in, or not a commit: nothing left to keep.
        if (!IsCommitId(commit) || !(await RunAsync(["cat-file", "-e", $"{commit}^{{commit}}"], ct)).Ok)
        {
            File.Delete(UnpushedFile);
            return;
        }

        var onARemoteBranch = await RunAsync(["for-each-ref", "--count=1", $"--contains={commit}", "refs/remotes/origin/"], ct);
        var merged = branch is not null && path is not null && !path.StartsWith('-') && IsBranchName(branch) &&
                     (await RunAsync(["diff", "--quiet", commit, $"refs/remotes/origin/{branch}", "--", path], ct)).ExitCode == 0;
        if ((onARemoteBranch.Ok && !string.IsNullOrWhiteSpace(onARemoteBranch.Stdout)) || merged)
        {
            File.Delete(UnpushedFile);
            return;
        }

        throw new UnpushedCommitException(
            $"The GitOps clone {CheckoutDirectory} holds commit {ArgoCdManifests.Short(commit)}, which an apply made with " +
            $"gitops.push off and which {Redact(repoUrl)} doesn't have yet: updating the clone would throw it away. " +
            $"Push it (git -C \"{CheckoutDirectory}\" push origin {commit}:refs/heads/{branch ?? "<branch>"}, or to a branch " +
            $"for a pull request), then run this again. To throw it away instead, delete {UnpushedFile}.");
    }

    private static bool IsBranchName(string branch)
    {
        try
        {
            CheckBranch(branch);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>True when git is on PATH.</summary>
    public static Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => runner.IsAvailableAsync("git", ["--version"], ct: ct);

    // ── What reaches git's command line ───────────────────────────────────────
    //
    // The repository URL and branch come from the settings, and commits from the rollout journal
    // and the controller's status. Git reads a value that starts with '-' as an option
    // (--upload-pack=<command> runs a program), and not every command accepts '--' before its
    // arguments (checkout -B <branch>), so each is checked before any git command runs.

    /// <summary>
    /// Throws unless <paramref name="repoUrl"/> can only be read as a repository and holds no
    /// password: the URL is committed in the controller's objects (an Argo CD Application's
    /// repoURL, a Flux GitRepository's url), applied to the cluster and printed in messages.
    /// </summary>
    internal static string CheckRepoUrl(string repoUrl)
    {
        if (string.IsNullOrWhiteSpace(repoUrl) || repoUrl.StartsWith('-') || repoUrl.Any(char.IsControl))
        {
            throw new InvalidOperationException(
                $"targetConfig.gitops.repoUrl '{repoUrl}' isn't a repository URL: it can't be empty, start with '-' or hold control characters.");
        }

        if (HasPassword(repoUrl))
        {
            throw new InvalidOperationException(
                $"targetConfig.gitops.repoUrl ({Redact(repoUrl)}) holds a password or token, which would be committed to the " +
                "repository in the controller's objects and applied to the cluster. Take it out of the URL: git reads " +
                "credentials from your credential helper or SSH agent, Argo CD from its repository credentials, and Flux " +
                "from a Secret named in targetConfig.flux.secretRef.");
        }

        return repoUrl;
    }

    /// <summary>True when the URL carries a password (<c>https://user:token@host/…</c>); a user name alone is fine.</summary>
    internal static bool HasPassword(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.UserInfo.Contains(':', StringComparison.Ordinal);

    /// <summary>The URL with any password replaced by <c>***</c>, for messages.</summary>
    public static string Redact(string url)
        => HasPassword(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? new UriBuilder(uri) { Password = "***" }.Uri.ToString()
            : url;

    /// <summary>Throws unless <paramref name="branch"/> is a branch name git accepts and can't take for an option.</summary>
    internal static string CheckBranch(string branch)
    {
        var invalid = string.IsNullOrWhiteSpace(branch) || branch.StartsWith('-') || branch.StartsWith('/') || branch.EndsWith('/') ||
                      branch.EndsWith('.') || branch.EndsWith(".lock", StringComparison.Ordinal) || branch == "@" ||
                      branch.Contains("..", StringComparison.Ordinal) || branch.Contains("@{", StringComparison.Ordinal) ||
                      branch.Contains("//", StringComparison.Ordinal) ||
                      branch.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\');
        return invalid
            ? throw new InvalidOperationException(
                $"targetConfig.gitops.branch '{branch}' isn't a branch name git accepts, such as 'main' or 'deploy/prod'.")
            : branch;
    }

    /// <summary>True when <paramref name="commit"/> is a commit id (4 to 64 hex digits), full or abbreviated.</summary>
    internal static bool IsCommitId([NotNullWhen(true)] string? commit)
        => commit is { Length: >= 4 and <= 64 } && commit.All(char.IsAsciiHexDigit);

    /// <summary>Checks that the repository can be read with the user's credentials.</summary>
    public async Task<(bool Ok, string? Error)> CanReadAsync(string repoUrl, CancellationToken ct = default)
    {
        CheckRepoUrl(repoUrl);
        var result = await RunAsync(["ls-remote", "--heads", "--", repoUrl], ct, inCheckout: false);
        return result.Ok ? (true, null) : (false, $"git can't read {repoUrl}: {result.ErrorOrOutput.Trim()}");
    }

    /// <summary>
    /// Makes the clone match the remote branch exactly, cloning it first when needed. Local
    /// changes are discarded. A commit made with push off that the remote doesn't have yet stops it
    /// instead (see <see cref="MarkUnpushedAsync"/>). When the branch doesn't exist yet the working
    /// tree is emptied and the first commit starts it. Returns whether the branch exists on the remote.
    /// </summary>
    public async Task<bool> SyncAsync(string repoUrl, string branch, CancellationToken ct = default)
    {
        CheckRepoUrl(repoUrl);
        CheckBranch(branch);
        if (!Directory.Exists(System.IO.Path.Combine(CheckoutDirectory, ".git")))
        {
            Directory.CreateDirectory(CheckoutDirectory);
            (await RunAsync(["clone", "--no-checkout", "--", repoUrl, CheckoutDirectory], ct, inCheckout: false))
                .EnsureSuccess($"git clone {repoUrl}");
        }
        else
        {
            (await RunAsync(["remote", "set-url", "origin", repoUrl], ct)).EnsureSuccess("git remote set-url");
        }

        (await RunAsync(["fetch", "--prune", "origin"], ct)).EnsureSuccess($"git fetch {repoUrl}");
        await KeepUnpushedAsync(repoUrl, ct);

        // ls-remote matches a pattern against the end of each ref: "deploy" also lists release/deploy. Only
        // the branch itself counts.
        var heads = await RunAsync(["ls-remote", "--heads", "origin", $"refs/heads/{branch}"], ct);
        heads.EnsureSuccess($"git ls-remote {repoUrl}");
        var exists = heads.Stdout.Split('\n').Any(line => line.Split('\t') is [_, var name] && name.Trim() == $"refs/heads/{branch}");
        if (exists)
        {
            (await RunAsync(["checkout", "--force", "-B", branch, $"origin/{branch}"], ct)).EnsureSuccess($"git checkout {branch}");
            (await RunAsync(["reset", "--hard", $"origin/{branch}"], ct)).EnsureSuccess("git reset");
        }
        else
        {
            logger.LogInformation("Branch {Branch} doesn't exist in {Repo} yet; the first commit creates it.", branch, repoUrl);
            (await RunAsync(["checkout", "--force", "--orphan", branch], ct)).EnsureSuccess($"git checkout --orphan {branch}");
            (await RunAsync(["rm", "-r", "-q", "--cached", "--ignore-unmatch", "."], ct)).EnsureSuccess("git rm");
        }

        (await RunAsync(["clean", "-f", "-d", "-x"], ct)).EnsureSuccess("git clean");
        return exists;
    }

    /// <summary>
    /// Stages everything under <paramref name="path"/> and commits it. Returns the new commit,
    /// or null when nothing changed.
    /// </summary>
    public async Task<string?> CommitAsync(string path, string message, string authorName, string authorEmail, CancellationToken ct = default)
    {
        (await RunAsync(["add", "--all", "--", path], ct)).EnsureSuccess("git add");
        // git judges a tracked file unchanged by its size and times, to the second: a file rewritten
        // with an equal-length change (a version tag) in the same second, on an inode the
        // filesystem reused, looks untouched, and the change wouldn't be committed. Re-read
        // the contents of the tracked files instead; the folder is small.
        (await RunAsync(["add", "--renormalize", "--", path], ct)).EnsureSuccess("git add --renormalize");
        var staged = await RunAsync(["diff", "--cached", "--quiet", "--", path], ct);
        if (staged.Ok)
        {
            return null;
        }

        (await RunAsync(
        [
            "-c", $"user.name={authorName}", "-c", $"user.email={authorEmail}",
            "commit", "--quiet", "-m", message, "--", path
        ], ct)).EnsureSuccess("git commit");
        return await HeadAsync(ct);
    }

    /// <summary>The commit checked out, or null on a branch without commits.</summary>
    public async Task<string?> HeadAsync(CancellationToken ct = default)
    {
        var result = await RunAsync(["rev-parse", "--verify", "--quiet", "HEAD"], ct);
        return result.Ok && !string.IsNullOrWhiteSpace(result.Stdout) ? result.Stdout.Trim() : null;
    }

    /// <summary>
    /// True when <paramref name="ancestor"/> is <paramref name="commit"/> or comes before it. Fetches
    /// once when the clone doesn't know one of them yet.
    /// </summary>
    public async Task<bool> IsAncestorAsync(string ancestor, string commit, CancellationToken ct = default)
    {
        // The commit a controller reports comes from the cluster: anything but an id isn't one.
        if (!IsCommitId(ancestor) || !IsCommitId(commit))
        {
            return false;
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await RunAsync(["merge-base", "--is-ancestor", ancestor, commit], ct);
            if (result.ExitCode is 0 or 1)
            {
                return result.ExitCode == 0;
            }

            if (attempt == 0)
            {
                await RunAsync(["fetch", "--quiet", "origin"], ct);
            }
        }

        return false;
    }

    /// <summary>
    /// Makes <paramref name="paths"/> in the working tree what they were at <paramref name="commit"/>:
    /// files added since are removed, and a path the commit didn't have is gone.
    /// </summary>
    public async Task RestorePathsAsync(string commit, IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (!IsCommitId(commit))
        {
            throw new InvalidOperationException($"'{commit}' isn't a commit id, so nothing can be restored from it.");
        }

        foreach (var path in paths)
        {
            (await RunAsync(["rm", "-r", "-q", "--ignore-unmatch", "--", path], ct)).EnsureSuccess("git rm");
            var known = await RunAsync(["cat-file", "-e", $"{commit}:{path}"], ct);
            if (known.Ok)
            {
                (await RunAsync(["checkout", commit, "--", path], ct)).EnsureSuccess($"git checkout {commit} -- {path}");
            }
        }
    }

    /// <summary>Pushes the current commit to <paramref name="branch"/>. Throws when the push is rejected.</summary>
    public async Task PushAsync(string branch, CancellationToken ct = default)
    {
        CheckBranch(branch);
        var result = await RunAsync(["push", "--porcelain", "origin", $"HEAD:refs/heads/{branch}"], ct);
        if (result.Ok)
        {
            return;
        }

        var error = result.ErrorOrOutput.Trim();
        if (error.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("fetch first", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Someone else pushed to {branch} while Deployify was working. Run apply again. ({error})");
        }

        throw new InvalidOperationException($"git push to {branch} failed: {error}");
    }

    private Task<ProcessResult> RunAsync(IReadOnlyList<string> args, CancellationToken ct, bool inCheckout = true)
        => _runner.RunAsync(new ProcessSpec("git", inCheckout ? ["-C", CheckoutDirectory, .. args] : args)
        {
            Env = s_env,
            Log = logger,
            LogTag = "git"
        }, ct);
}

/// <summary>The clone holds a commit made with push off that the remote doesn't have yet (<see cref="GitRunner.MarkUnpushedAsync"/>).</summary>
public sealed class UnpushedCommitException(string message) : InvalidOperationException(message);
