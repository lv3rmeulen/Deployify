using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Core.Services;

/// <summary>
/// Moves a freshly written temp file over its destination, the last step of every atomic write.
/// Windows refuses to replace a file that another process has open without delete sharing
/// ("Access to the path is denied"): an antivirus or the search indexer does that for a moment
/// after a file is written, and a script can be open in another deployify run. So on Windows the
/// move is tried again for about four and a half seconds before the error is let through. On
/// other systems a rename replaces an open file, and an error is real at once.
/// </summary>
public static class FileReplace
{
    private const int Attempts = 20;

    public static async Task ReplaceAsync(string source, string destination, CancellationToken ct = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (Retry(ex, attempt))
            {
                await Task.Delay(Wait(attempt), ct);
            }
        }
    }

    /// <summary>The same, blocking: for code that writes under a lock.</summary>
    public static void Replace(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (Retry(ex, attempt))
            {
                Thread.Sleep(Wait(attempt));
            }
        }
    }

    private static bool Retry(Exception ex, int attempt)
        => ex is UnauthorizedAccessException or IOException && OperatingSystem.IsWindows() && attempt < Attempts;

    private static TimeSpan Wait(int attempt) => TimeSpan.FromMilliseconds(Math.Min(50 * attempt, 250));
}
