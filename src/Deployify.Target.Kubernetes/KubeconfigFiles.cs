using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Keeps the kubeconfigs Deployify writes in its own folders (which hold a bearer token or a
/// client certificate) only as long as the run that wrote them. The OpenShift and OVHcloud targets
/// name theirs <c>{…}-{16 hex digits}-{process id}.kubeconfig</c>. A run deletes its files when the target is disposed (as
/// <c>aspire deploy</c> does) and, failing that, when the process exits. Files a run couldn't
/// delete (it was killed, or crashed) are deleted by the next run that writes one.
/// </summary>
/// <remarks>
/// A kubeconfig set with openshift.kubeconfigPath or ovhcloud.kubeconfigPath is the user's and is
/// never deleted.
/// </remarks>
internal static partial class KubeconfigFiles
{
    /// <summary>How old a kubeconfig named without a process ID (an older Deployify's) must be to be deleted.</summary>
    internal static readonly TimeSpan UnownedMaxAge = TimeSpan.FromDays(1);

    /// <summary>How old a temporary file from an interrupted write must be to be deleted.</summary>
    internal static readonly TimeSpan TempMaxAge = TimeSpan.FromHours(1);

    private static readonly Lock s_lock = new();

    /// <summary>Files this process wrote, with how many targets use each.</summary>
    private static readonly Dictionary<string, int> s_owned = new(PathComparer);

    private static bool s_exitHooked;
    /// <summary>Folders already swept in this process.</summary>
    private static readonly HashSet<string> s_swept = new(PathComparer);

    private static StringComparer PathComparer
        => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    [GeneratedRegex(@"-[0-9a-f]{16}-(?<pid>[0-9]+)\.kubeconfig$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnedName();

    /// <summary>
    /// Deletes what earlier runs left in <paramref name="directory"/>, once per folder and process, before
    /// this one writes its first file there.
    /// </summary>
    public static void SweepOnce(string directory)
    {
        lock (s_lock)
        {
            if (!s_swept.Add(Path.GetFullPath(directory)))
            {
                return;
            }
        }

        Sweep(directory, DateTime.UtcNow, RunningSince);
    }

    /// <summary>
    /// Deletes, from <paramref name="directory"/>: kubeconfigs whose run has ended (no process
    /// with their ID, or one that started after the file was written, so the ID was reused);
    /// kubeconfigs an older Deployify wrote, once a day old; and temporary files of interrupted
    /// writes, once an hour old. Returns the files deleted. A file that can't be deleted is left.
    /// </summary>
    internal static IReadOnlyList<string> Sweep(string directory, DateTime nowUtc, Func<int, DateTime?> runningSince)
    {
        var deleted = new List<string>();
        if (!Directory.Exists(directory))
        {
            return deleted;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return deleted;
        }

        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            DateTime written;
            try
            {
                written = File.GetLastWriteTimeUtc(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            bool stale;
            if (name.StartsWith('.') && name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                stale = nowUtc - written > TempMaxAge;
            }
            else if (!name.EndsWith(".kubeconfig", StringComparison.Ordinal))
            {
                continue;
            }
            else if (OwnedName().Match(name) is { Success: true } match
                     && int.TryParse(match.Groups["pid"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                if (pid == Environment.ProcessId)
                {
                    continue;
                }

                stale = runningSince(pid) is not { } started || started > written;
            }
            else
            {
                stale = nowUtc - written > UnownedMaxAge;
            }

            if (stale && TryDelete(file))
            {
                deleted.Add(file);
            }
        }

        return deleted;
    }

    /// <summary>Records that a target uses <paramref name="path"/>, and deletes it when the process exits.</summary>
    public static void Acquire(string path)
    {
        lock (s_lock)
        {
            s_owned[path] = s_owned.GetValueOrDefault(path) + 1;
            if (!s_exitHooked)
            {
                s_exitHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteAll();
            }
        }
    }

    /// <summary>A target is done with <paramref name="path"/>: deleted once no target uses it.</summary>
    public static void Release(string path)
    {
        lock (s_lock)
        {
            if (!s_owned.TryGetValue(path, out var count))
            {
                return;
            }

            if (count > 1)
            {
                s_owned[path] = count - 1;
                return;
            }

            s_owned.Remove(path);
        }

        TryDelete(path);
    }

    /// <summary>Deletes every file this process wrote. Runs when the process exits.</summary>
    internal static void DeleteAll()
    {
        string[] paths;
        lock (s_lock)
        {
            paths = [.. s_owned.Keys];
            s_owned.Clear();
        }

        foreach (var path in paths)
        {
            TryDelete(path);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// When the process with this ID started (UTC), or null when there is none. When that can't be
    /// read (another user's process), <see cref="DateTime.MinValue"/>, so its files are kept.
    /// </summary>
    private static DateTime? RunningSince(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime();
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // It exited between the two calls.
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException)
        {
            return DateTime.MinValue;
        }
    }
}
