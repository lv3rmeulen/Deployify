using System;
using System.IO;
using System.Text;

namespace Deployify.Core.Processes;

/// <summary>
/// A script written for one run into a new folder only the current user can open, and deleted
/// with it afterward. Each run gets a folder with a random name that didn't exist before, so
/// nobody else on the machine can put a file of their own where Deployify runs its script, as
/// they could in a shared folder such as /tmp under a name that is the same for everyone.
/// </summary>
public sealed class PrivateScript : IDisposable
{
    private readonly string _directory;

    private PrivateScript(string directory, string path)
    {
        _directory = directory;
        Path = path;
    }

    /// <summary>The script's full path.</summary>
    public string Path { get; }

    /// <summary>
    /// Writes <paramref name="content"/> (UTF-8, no byte order mark) as <paramref name="fileName"/>
    /// in a new folder under the temp folder: mode 700 on Unix, and on Windows the user's own temp
    /// folder, which only they can open.
    /// </summary>
    public static PrivateScript Write(string fileName, string content)
    {
        var directory = Directory.CreateTempSubdirectory("deployify-").FullName;
        try
        {
            var path = System.IO.Path.Combine(directory, System.IO.Path.GetFileName(fileName));
            File.WriteAllText(path, content, new UTF8Encoding(false));
            return new PrivateScript(directory, path);
        }
        catch
        {
            TryDelete(directory);
            throw;
        }
    }

    public void Dispose() => TryDelete(_directory);

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover folder holds only Deployify's own script.
        }
    }
}
