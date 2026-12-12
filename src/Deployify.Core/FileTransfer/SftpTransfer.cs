using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// Uploads with the OpenSSH <c>sftp</c> client in batch mode, with key authentication like
/// the targets' own <c>ssh</c>. The file goes to <c>{name}.part</c> and is renamed when complete.
/// </summary>
internal sealed class SftpTransfer(FileTransferConfig config, FileTransferContext context, IProcessRunner processes, ILogger logger)
    : IFileTransfer
{
    private string Host => FileTransfers.Expand(string.IsNullOrWhiteSpace(config.Host) ? context.DeployHost : config.Host.Trim(), context.DeployHost);

    public string Describe => $"SFTP to {FileTransfers.HostName(Host)}";

    /// <summary>Where the target's root is, in SFTP's terms: the root itself, with C:\x written /C:/x on Windows.</summary>
    internal string Root
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(config.Root))
            {
                return FileTransfers.Expand(config.Root.Trim(), context.DeployHost).TrimEnd('/') is { Length: > 0 } r ? r : "/";
            }

            if (!context.WindowsServer)
            {
                return context.TargetRoot.TrimEnd('/') is { Length: > 0 } r ? r : "/";
            }

            var path = context.TargetRoot.Replace('\\', '/').TrimEnd('/');
            return path.StartsWith('/') ? path : "/" + path;
        }
    }

    internal string RemotePath(string remotePath)
        => Root.TrimEnd('/') + "/" + string.Join('/', FileTransfers.RelativeSegments(context.TargetRoot, remotePath, context.WindowsServer));

    public async Task<string?> UnavailableReasonAsync(CancellationToken ct)
    {
        try
        {
            // sftp has no version flag: started without a host, it prints its usage and exits non-zero.
            await processes.RunAsync(new ProcessSpec("sftp", []) { Timeout = TimeSpan.FromSeconds(30) }, ct);
            return null;
        }
        catch (ToolNotFoundException)
        {
            return $"sftp was not found: install the OpenSSH client to upload with {context.Setting}.method Sftp.";
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
    {
        var result = await RunAsync($"cd {Quote(Root)}\n", "sftp-check", TimeSpan.FromMinutes(1), workingDirectory: null, ct);
        return result.Ok ? [] : [$"{Describe} can't open {Root}: {Message(result)}"];
    }

    public async Task UploadAsync(string localFile, string remotePath, CancellationToken ct)
    {
        var target = RemotePath(remotePath);
        var part = target + ".part";
        var batch = new StringBuilder()
            .Append("-rm ").Append(Quote(part)).Append('\n')
            .Append("put ").Append(Quote(Path.GetFileName(localFile))).Append(' ').Append(Quote(part)).Append('\n')
            .Append("-rm ").Append(Quote(target)).Append('\n')
            .Append("rename ").Append(Quote(part)).Append(' ').Append(Quote(target)).Append('\n')
            .ToString();

        logger.LogInformation("Uploading {Archive} with {Transfer}", Path.GetFileName(localFile), Describe);

        // The local side is a file name in its own folder, as for scp: a Windows drive letter
        // can't be misread, and nothing in the local path needs quoting for sftp.
        var result = await RunAsync(batch, "sftp", TimeSpan.FromMinutes(30), Path.GetDirectoryName(Path.GetFullPath(localFile)), ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"{Describe} failed uploading {target}: {Message(result)}");
        }
    }

    internal List<string> Args()
    {
        List<string> args = ["-b", "-", "-q", "-o", "BatchMode=yes", "-o", "ConnectTimeout=20"];
        if (config.Port is { } port)
        {
            args.AddRange(["-P", port.ToString(CultureInfo.InvariantCulture)]);
        }

        if ((string.IsNullOrWhiteSpace(config.KeyFilePath) ? context.KeyFilePath : config.KeyFilePath) is { Length: > 0 } key)
        {
            args.AddRange(["-i", key]);
        }

        if ((string.IsNullOrWhiteSpace(config.UserName) ? context.UserName : config.UserName) is { Length: > 0 } user)
        {
            args.AddRange(["-o", "User=" + user]);
        }

        // "--" ends the options, so the host is never read as one (see FileTransfers.WhyNotHost).
        args.AddRange(["--", Host]);
        return args;
    }

    private Task<ProcessResult> RunAsync(string batch, string tag, TimeSpan timeout, string? workingDirectory, CancellationToken ct)
        => processes.RunAsync(new ProcessSpec("sftp", Args())
        {
            Stdin = batch, WorkingDirectory = workingDirectory, Log = logger, LogTag = tag, Timeout = timeout
        }, ct);

    private static string Message(ProcessResult result)
        => result.ErrorOrOutput.Trim() is { Length: > 0 } m ? m : $"exit code {result.ExitCode}";

    /// <summary>A path for an sftp batch file: in double quotes, which sftp's own parser reads.</summary>
    internal static string Quote(string path)
    {
        if (path.IndexOfAny(['"', '\\', '\n', '\r']) >= 0)
        {
            throw new InvalidOperationException($"'{path}' has a quote, a backslash or a line break in it, which sftp can't be given.");
        }

        return "\"" + path + "\"";
    }
}
