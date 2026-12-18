using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Nomad;

/// <summary>
/// The zip <c>deployify package</c> uploads for a raw_exec job: a project's publish output plus
/// <see cref="StartScript"/>, which starts the app. The job runs the script with <c>/bin/sh</c>,
/// so it doesn't matter that a zip made on Windows carries no executable bit, nor what the app's
/// executable is called.
/// </summary>
public static class RawExecPackage
{
    /// <summary>The launcher in every package, next to the publish output.</summary>
    public const string StartScript = "deployify-start.sh";

    /// <summary>The job's command: the launcher, run by the shell, from the folder the artifact unpacks to.</summary>
    public const string Shell = "/bin/sh";

    /// <summary>Where the job finds the launcher once the artifact is unpacked.</summary>
    public const string ScriptPath = "local/" + StartScript;

    /// <summary>
    /// The app's entry assembly name, from the <c>{name}.runtimeconfig.json</c> that <c>dotnet
    /// publish</c> writes next to it. Throws when the folder holds none, or several and none is
    /// named <paramref name="preferred"/>.
    /// </summary>
    public static string EntryAssembly(string publishDirectory, string? preferred = null)
    {
        const string suffix = ".runtimeconfig.json";
        var names = Directory.GetFiles(publishDirectory, "*" + suffix)
            .Select(p => Path.GetFileName(p)[..^suffix.Length])
            .Order(StringComparer.Ordinal)
            .ToList();
        return names.Count switch
        {
            0 => throw new InvalidOperationException(
                $"{publishDirectory} holds no *{suffix}, so it isn't the publish output of a .NET app."),
            1 => names[0],
            _ => names.FirstOrDefault(n => string.Equals(n, preferred, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException(
                     $"{publishDirectory} holds several apps ({string.Join(", ", names)}); publish each project to a folder of its own.")
        };
    }

    /// <summary>
    /// The launcher for <paramref name="app"/>: its executable when there is one (a publish for a
    /// runtime), made executable first; otherwise <c>dotnet {app}.dll</c>, which needs the .NET
    /// runtime on the node.
    /// </summary>
    public static string Script(string app)
    {
        var quoted = "'" + app.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return "#!/bin/sh\n" +
               "# Written by deployify package. Starts the app next to this script; the zip may not\n" +
               "# have kept its executable bit.\n" +
               $"app={quoted}\n" +
               "here=$(dirname \"$0\")\n" +
               "if [ -f \"$here/$app\" ]; then\n" +
               "  chmod +x \"$here/$app\" 2>/dev/null\n" +
               "  exec \"$here/$app\" \"$@\"\n" +
               "fi\n" +
               "exec dotnet \"$here/$app.dll\" \"$@\"\n";
    }

    /// <summary>
    /// Zips <paramref name="publishDirectory"/> with the launcher for its app into
    /// <paramref name="zipPath"/> and returns the app's name and the zip's checksum
    /// (<c>sha256:&lt;hex&gt;</c>, the form Nomad's artifact <c>checksum</c> takes).
    /// </summary>
    public static async Task<(string App, string Checksum)> CreateAsync(
        string publishDirectory, string zipPath, string? preferredApp, CancellationToken ct)
    {
        var app = EntryAssembly(publishDirectory, preferredApp);
        if (File.Exists(Path.Combine(publishDirectory, StartScript)))
        {
            throw new InvalidOperationException($"{publishDirectory} already has a {StartScript}; Deployify writes its own.");
        }

        File.Delete(zipPath);
        await ZipFile.CreateFromDirectoryAsync(publishDirectory, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false, ct);
        await using (var zip = await ZipFile.OpenAsync(zipPath, ZipArchiveMode.Update, ct))
        {
            var entry = zip.CreateEntry(StartScript, CompressionLevel.Optimal);
            await using var stream = await entry.OpenAsync(ct);
            await stream.WriteAsync(new UTF8Encoding(false).GetBytes(Script(app)), ct);
        }

        return (app, await ChecksumAsync(zipPath, ct));
    }

    /// <summary><c>sha256:&lt;hex&gt;</c> of a file.</summary>
    public static async Task<string> ChecksumAsync(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }
}
