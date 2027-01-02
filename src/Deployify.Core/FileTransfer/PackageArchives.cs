using System;
using System.IO;
using System.IO.Compression;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// A published package folder as one archive, for uploading: <c>.tar.gz</c> for Linux servers,
/// <c>.zip</c> for Windows ones. Made once per package, next to the folder.
/// </summary>
public static class PackageArchives
{
    /// <summary>
    /// The archive at <paramref name="archivePath"/>, made from <paramref name="packageDirectory"/>
    /// unless it exists already. Its name should carry the package's hash, so a changed package
    /// gets a new one; older archives of the same kind in that folder are removed.
    /// </summary>
    public static async Task<string> EnsureAsync(string packageDirectory, string archivePath, CancellationToken ct)
    {
        if (File.Exists(archivePath))
        {
            return archivePath;
        }

        var zip = archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!zip && !archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"{archivePath} is neither a .zip nor a .tar.gz.", nameof(archivePath));
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(archivePath))!;
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir, zip ? "package-*.zip" : "package-*.tar.gz"))
        {
            File.Delete(old); // an earlier build's
        }

        var temp = archivePath + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (zip)
            {
                await ZipFile.CreateFromDirectoryAsync(packageDirectory, temp, CompressionLevel.Optimal, includeBaseDirectory: false, ct);
            }
            else
            {
                await using var file = File.Create(temp);
                await using var gzip = new GZipStream(file, CompressionLevel.Optimal);
                await TarFile.CreateFromDirectoryAsync(packageDirectory, gzip, includeBaseDirectory: false, ct);
            }

            await FileReplace.ReplaceAsync(temp, archivePath, ct);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return archivePath;
    }

    /// <summary>
    /// The archive's SHA-256 (lowercase hex), which the server checks before unpacking an upload,
    /// so an archive changed on the way (a plain FTP upload) or where it waits is never run.
    /// </summary>
    public static async Task<string> HashAsync(string archivePath, CancellationToken ct)
    {
        await using var file = File.OpenRead(archivePath);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }
}
