using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// Copies to a network share or a mounted folder that holds the target's root, with the access
/// this machine already has to it (the current Windows identity, <c>net use</c>, a mount).
/// </summary>
internal sealed class ShareTransfer(FileTransferConfig config, FileTransferContext context, ILogger logger) : IFileTransfer
{
    internal string Root => FileTransfers.Expand(config.Root?.Trim() ?? "", context.DeployHost);

    public string Describe => $"a copy to {Root}";

    public Task<string?> UnavailableReasonAsync(CancellationToken ct)
        => Task.FromResult(string.IsNullOrWhiteSpace(config.Root)
            ? $"{context.Setting}.root is needed with Share: the share or folder that holds the target's root."
            : null);

    public Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Directory.Exists(Root)
            ? []
            : [$"{Root} can't be opened from this machine (check the path and that this account can write to it)"]);

    internal string LocalPath(string remotePath)
        => Path.Combine([Root, .. FileTransfers.RelativeSegments(context.TargetRoot, remotePath, context.WindowsServer)]);

    public async Task UploadAsync(string localFile, string remotePath, CancellationToken ct)
    {
        var target = LocalPath(remotePath);
        var part = target + ".part";
        logger.LogInformation("Uploading {Archive} with {Transfer}", Path.GetFileName(localFile), Describe);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var source = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
            await using (var destination = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await source.CopyToAsync(destination, ct);
            }

            await FileReplace.ReplaceAsync(part, target, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(part);
            throw new InvalidOperationException($"Copying the package to {target} failed: {ex.Message}", ex);
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // left for the target's cleanup of the incoming folder
        }
    }
}
