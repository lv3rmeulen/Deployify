using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// Puts one file on a server, at a path under the target's root. Used by the host and IIS
/// targets in place of their own copy when <see cref="FileTransferConfig.Method"/> says so.
/// </summary>
public interface IFileTransfer
{
    /// <summary>The method and server, for messages: "SFTP to web01".</summary>
    string Describe { get; }

    /// <summary>Why uploads can't work from here (a missing client, a setting left out), or null when they can.</summary>
    Task<string?> UnavailableReasonAsync(CancellationToken ct);

    /// <summary>Connects and looks at the root folder. Returns the problems found, empty when none.</summary>
    Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct);

    /// <summary>
    /// Uploads <paramref name="localFile"/> to <paramref name="remotePath"/>, a path on the server
    /// under the target's root as the target sees it (<c>/opt/deployify/api/incoming/r1.tar.gz</c>,
    /// <c>C:\deployify\api\incoming\r1.zip</c>). The file appears there whole or not at all.
    /// </summary>
    Task UploadAsync(string localFile, string remotePath, CancellationToken ct);
}

/// <summary>Where an upload goes and what to fall back on, from the target.</summary>
/// <param name="Setting">The setting's name in messages: "host.files" or "iis.files".</param>
/// <param name="TargetRoot">The target's root folder on the server (host.root, iis.sitesRoot).</param>
/// <param name="WindowsServer">The server runs Windows, so its paths use drive letters and backslashes.</param>
/// <param name="DeployHost">The machine being deployed to, which <c>{host}</c> stands for.</param>
/// <param name="UserName">The target's own user name, which SFTP falls back on.</param>
/// <param name="KeyFilePath">The target's own SSH key, which SFTP falls back on.</param>
/// <param name="PasswordEnvVar">Where an FTP password comes from when none is set.</param>
public sealed record FileTransferContext(
    string Setting,
    string TargetRoot,
    bool WindowsServer,
    string DeployHost,
    string? UserName,
    string? KeyFilePath,
    string PasswordEnvVar);

public static class FileTransfers
{
    /// <summary>
    /// The transfer <paramref name="config"/> describes, or null for
    /// <see cref="FileTransferMethod.Session"/>, where the target copies the package itself.
    /// </summary>
    public static IFileTransfer? Create(
        FileTransferConfig? config, FileTransferContext context, IProcessRunner processes, ILogger logger)
        => config?.Method switch
        {
            null or FileTransferMethod.Session => null,
            FileTransferMethod.Sftp => new SftpTransfer(config, context, processes, logger),
            FileTransferMethod.Ftps or FileTransferMethod.Ftp => new FtpTransfer(config, context, processes, logger),
            FileTransferMethod.Share => new ShareTransfer(config, context, logger),
            _ => throw new ArgumentOutOfRangeException(nameof(config), config.Method, "Unknown file transfer method.")
        };

    /// <summary>
    /// Problems with the settings, found without contacting anything. <paramref name="remote"/>
    /// is false when the target deploys to the machine Deployify runs on, where nothing is uploaded.
    /// </summary>
    public static IReadOnlyList<string> Validate(FileTransferConfig? config, string setting, bool remote)
    {
        if (config is null || config.UsesSession)
        {
            return [];
        }

        var errors = new List<string>();
        if (!remote)
        {
            errors.Add($"{setting}.method is {config.Method}, but this target deploys to the machine Deployify runs on, " +
                       "where packages are copied directly; remove it or set the server to deploy to");
        }

        if (config.Method is FileTransferMethod.Ftp && !config.AllowInsecure)
        {
            errors.Add($"{setting}.method Ftp sends the password and the package unencrypted: use Ftps or Sftp, " +
                       $"or set {setting}.allowInsecure to true");
        }

        if (config.Method is FileTransferMethod.Ftp or FileTransferMethod.Ftps or FileTransferMethod.Share &&
            string.IsNullOrWhiteSpace(config.Root))
        {
            errors.Add(config.Method == FileTransferMethod.Share
                ? $"{setting}.root is needed with Share: the share or folder that holds the target's root (e.g. \\\\{{host}}\\deployify$)"
                : $"{setting}.root is needed with {config.Method}: where the target's root is, as the FTP server shows it");
        }

        if (config.Port is <= 0 or > 65535)
        {
            errors.Add($"{setting}.port {config.Port} is not a port number");
        }

        if (!string.IsNullOrWhiteSpace(config.Host) && WhyNotHost(config.Host.Trim()) is { } badHost)
        {
            errors.Add($"{setting}.host {badHost}");
        }

        if (config.Method != FileTransferMethod.Ftps && !string.IsNullOrWhiteSpace(config.CaCertificateFile))
        {
            errors.Add($"{setting}.caCertificateFile only applies to Ftps");
        }

        if (config.Method is FileTransferMethod.Sftp or FileTransferMethod.Share && !string.IsNullOrWhiteSpace(config.Password))
        {
            errors.Add($"{setting}.password only applies to Ftp and Ftps ({config.Method} " +
                       (config.Method == FileTransferMethod.Sftp ? "uses keyFilePath" : "uses the share's own access") + ")");
        }

        return errors;
    }

    /// <summary><paramref name="value"/> with <c>{host}</c> replaced by the machine being deployed to.</summary>
    internal static string Expand(string value, string deployHost)
        => value.Replace("{host}", HostName(deployHost), StringComparison.OrdinalIgnoreCase);

    /// <summary>The host name without a <c>user@</c> in front.</summary>
    internal static string HostName(string host) => host[(host.LastIndexOf('@') + 1)..];

    /// <summary>
    /// Why <paramref name="host"/> can't be given to ssh, scp or sftp, or null when it can. A host
    /// that starts with '-' would be read as an option (-oProxyCommand=…, which runs a command),
    /// and one with spaces or control characters as more than one argument or a broken one.
    /// </summary>
    public static string? WhyNotHost(string host)
    {
        if (host.StartsWith('-'))
        {
            return $"'{host}' starts with '-', which ssh, scp and sftp would read as an option";
        }

        return host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            ? $"'{host}' has a space or control character in it"
            : null;
    }

    /// <summary>
    /// The folders from the target's root down to <paramref name="remotePath"/>, which must be
    /// inside it: <c>["api", "incoming", "r1.zip"]</c>.
    /// </summary>
    internal static IReadOnlyList<string> RelativeSegments(string targetRoot, string remotePath, bool windows)
    {
        static string[] Split(string path, bool windows)
            => path.Split(windows ? ['\\', '/'] : ['/'], StringSplitOptions.RemoveEmptyEntries);

        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Split(targetRoot, windows);
        var path = Split(remotePath, windows);
        if (path.Length <= root.Length || !root.Select((s, i) => string.Equals(s, path[i], comparison)).All(x => x))
        {
            throw new InvalidOperationException($"{remotePath} is not under {targetRoot}, so it can't be uploaded.");
        }

        var rest = path[root.Length..];
        if (rest.Any(s => s is "." or ".."))
        {
            throw new InvalidOperationException($"{remotePath} has '.' or '..' in it, so it can't be uploaded.");
        }

        return rest;
    }
}
