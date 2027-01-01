using System;
using System.IO;
using System.Linq;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>
/// The commit an application's directory is checked out at, read from its <c>.git</c> files: it is
/// what an approved promotion deploys the manifest of.
/// </summary>
public sealed record GitCheckout(string? Branch, string Commit)
{
    /// <summary>Null when <paramref name="directory"/> isn't in a git checkout, or its files can't be read.</summary>
    public static GitCheckout? Read(string directory)
    {
        try
        {
            return GitDirectory(directory) is { } git ? ReadHead(git) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string? GitDirectory(string directory)
    {
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
        {
            var git = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(git))
            {
                return git;
            }

            // A worktree or submodule has a file that says where the directory is.
            if (File.Exists(git) && File.ReadAllText(git).Trim() is var text && text.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                return Path.GetFullPath(Path.Combine(current.FullName, text["gitdir:".Length..].Trim()));
            }
        }

        return null;
    }

    private static GitCheckout? ReadHead(string git)
    {
        var head = File.ReadAllText(Path.Combine(git, "HEAD")).Trim();
        if (!head.StartsWith("ref:", StringComparison.Ordinal))
        {
            return new GitCheckout(null, head);
        }

        // A worktree keeps its branches in the main checkout's .git.
        var common = Path.Combine(git, "commondir");
        var root = File.Exists(common) ? Path.GetFullPath(Path.Combine(git, File.ReadAllText(common).Trim())) : git;

        var name = head["ref:".Length..].Trim();
        var loose = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
        var packed = Path.Combine(root, "packed-refs");
        var commit = File.Exists(loose)
            ? File.ReadAllText(loose).Trim()
            : File.Exists(packed)
                ? File.ReadLines(packed).FirstOrDefault(l => l.EndsWith(" " + name, StringComparison.Ordinal))?.Split(' ')[0]
                : null;
        return commit is null ? null : new GitCheckout(name.Replace("refs/heads/", "", StringComparison.Ordinal), commit);
    }
}
