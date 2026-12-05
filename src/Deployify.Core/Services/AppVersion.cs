using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;

namespace Deployify.Core.Services;

/// <summary>
/// Works out the version of the application being released (not Deployify's own version), for
/// the release record: <c>2.4.0</c> where the commit only says <c>5d07be1</c>.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Variable"/> always wins, in every run, so a pipeline or the control plane can name
/// the version outright. When images are built in this run, the version is otherwise the git tag
/// of the commit being built: the CI's tag variable (GitHub Actions, GitLab CI, Azure Pipelines),
/// else <c>git describe --tags --exact-match HEAD</c> when the working tree has no uncommitted
/// changes. A commit without a tag has no version; nothing is made up from branch names.
/// </para>
/// <para>
/// A leading <c>v</c> before a digit is dropped, so the tag <c>v2.4.0</c> is version <c>2.4.0</c>.
/// </para>
/// </remarks>
public static class AppVersion
{
    /// <summary>Names the application's version outright.</summary>
    public const string Variable = "DEPLOYIFY_APP_VERSION";

    private static readonly TimeSpan s_gitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The version <see cref="Variable"/> names, or null when it isn't set.</summary>
    public static string? FromVariable(Func<string, string?>? getEnvironmentVariable = null)
        => Normalize((getEnvironmentVariable ?? Environment.GetEnvironmentVariable)(Variable));

    /// <summary>
    /// The version of the commit being built in <paramref name="directory"/>, or null when there
    /// is none (no variable, and the commit has no tag or the working tree has changes).
    /// </summary>
    public static async Task<string?> ResolveAsync(
        string directory,
        Func<string, string?>? getEnvironmentVariable = null,
        IProcessRunner? runner = null,
        CancellationToken ct = default)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        string? Get(string name) => getEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;

        if (FromVariable(getEnvironmentVariable) is { } named)
        {
            return named;
        }

        // GitHub Actions, on a tag push.
        if (Get("GITHUB_REF_TYPE") == "tag" && Normalize(Get("GITHUB_REF_NAME")) is { } github)
        {
            return github;
        }

        // GitLab CI, in a tag pipeline.
        if (Normalize(Get("CI_COMMIT_TAG")) is { } gitlab)
        {
            return gitlab;
        }

        // Azure Pipelines, on a tag build.
        const string tagsRef = "refs/tags/";
        if (Get("BUILD_SOURCEBRANCH") is { } branch && branch.StartsWith(tagsRef, StringComparison.Ordinal) &&
            Normalize(branch[tagsRef.Length..]) is { } azure)
        {
            return azure;
        }

        runner ??= ProcessRunner.Default;
        try
        {
            var described = await runner.RunAsync(new ProcessSpec("git", ["describe", "--tags", "--exact-match", "HEAD"])
            {
                WorkingDirectory = directory, Timeout = s_gitTimeout
            }, ct);
            if (!described.Ok || Normalize(described.Stdout) is not { } tag)
            {
                return null;
            }

            // A tag on HEAD says nothing about a build of uncommitted changes.
            var status = await runner.RunAsync(new ProcessSpec("git", ["status", "--porcelain", "--untracked-files=no"])
            {
                WorkingDirectory = directory, Timeout = s_gitTimeout
            }, ct);
            return status.Ok && string.IsNullOrWhiteSpace(status.Stdout) ? tag : null;
        }
        catch (Exception ex) when (ex is ToolNotFoundException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// The version as written, trimmed, without a leading <c>v</c> before a digit. Null for an
    /// empty value, or one with whitespace or control characters inside it.
    /// </summary>
    public static string? Normalize(string? value)
    {
        var version = value?.Trim();
        if (string.IsNullOrEmpty(version) || version.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        return version.Length > 1 && version[0] is 'v' or 'V' && char.IsAsciiDigit(version[1]) ? version[1..] : version;
    }
}
