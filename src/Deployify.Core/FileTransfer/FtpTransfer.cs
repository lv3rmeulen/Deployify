using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// Uploads over FTP with <c>curl</c>, which ships with Windows 10 and later and with most Linux
/// distributions. FTPS is explicit TLS (<c>--ssl-reqd</c>), so the login never goes out in the
/// clear. curl reads its settings, the password included, from standard input, never from the
/// command line. The file goes to <c>{name}.part</c> and is renamed when complete.
/// </summary>
internal sealed class FtpTransfer(FileTransferConfig config, FileTransferContext context, IProcessRunner processes, ILogger logger)
    : IFileTransfer
{
    private bool Secure => config.Method == FileTransferMethod.Ftps;

    private string Host => FileTransfers.Expand(string.IsNullOrWhiteSpace(config.Host) ? context.DeployHost : config.Host.Trim(), context.DeployHost);

    public string Describe => $"{(Secure ? "FTPS" : "FTP")} to {FileTransfers.HostName(Host)}";

    public async Task<string?> UnavailableReasonAsync(CancellationToken ct)
    {
        var errors = FileTransfers.Validate(config, context.Setting, remote: true);
        if (errors.Count > 0)
        {
            return errors[0] + ".";
        }

        ProcessResult result;
        try
        {
            result = await processes.RunAsync(new ProcessSpec("curl", ["--version"]) { Timeout = TimeSpan.FromSeconds(30) }, ct);
        }
        catch (Exception ex) when (ex is ToolNotFoundException or TimeoutException)
        {
            return $"curl was not found: install curl to upload with {context.Setting}.method {config.Method}.";
        }

        var protocol = Secure ? "ftps" : "ftp";
        var protocols = result.Stdout.Split('\n')
            .FirstOrDefault(l => l.StartsWith("Protocols:", StringComparison.OrdinalIgnoreCase))?["Protocols:".Length..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return result.Ok && !protocols.Contains(protocol, StringComparer.OrdinalIgnoreCase)
            ? $"this curl can't do {protocol.ToUpperInvariant()} (curl --version doesn't list it); install a curl built with it."
            : null;
    }

    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
    {
        var settings = Settings(Url([]) + "/");
        settings.Add("list-only");
        var result = await RunAsync(settings, "ftp-check", TimeSpan.FromMinutes(1), ct);
        return result.Ok ? [] : [$"{Describe} can't open {config.Root}: {Message(result)}"];
    }

    public async Task UploadAsync(string localFile, string remotePath, CancellationToken ct)
    {
        var segments = FileTransfers.RelativeSegments(context.TargetRoot, remotePath, context.WindowsServer);
        var name = segments[^1];
        var part = name + ".part";
        if (UnsafeForCommand(name))
        {
            throw new InvalidOperationException($"'{name}' can't be sent in an FTP command.");
        }

        var settings = Settings(Url([.. segments.Take(segments.Count - 1), part]));
        settings.Add($"upload-file = {Value(Path.GetFullPath(localFile))}");
        settings.Add("ftp-create-dirs");

        // After the upload, in the file's folder: replace the old file, if any, with the new one.
        settings.Add($"quote = {Value("-*DELE " + name)}");
        settings.Add($"quote = {Value("-RNFR " + part)}");
        settings.Add($"quote = {Value("-RNTO " + name)}");

        logger.LogInformation("Uploading {Archive} with {Transfer}", Path.GetFileName(localFile), Describe);
        if (!Secure)
        {
            logger.LogWarning("{Setting}.method is Ftp: the password and the package go to {Host} unencrypted.", context.Setting, FileTransfers.HostName(Host));
        }

        var result = await RunAsync(settings, "ftp", TimeSpan.FromMinutes(30), ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"{Describe} failed uploading {string.Join('/', segments)}: {Message(result)}");
        }
    }

    /// <summary>
    /// The URL of a path under <see cref="FileTransferConfig.Root"/>. A root with a leading '/'
    /// starts at the top of the server (%2F), otherwise at the login folder.
    /// </summary>
    internal string Url(IReadOnlyList<string> segments)
    {
        var root = FileTransfers.Expand(config.Root?.Trim() ?? "", context.DeployHost).Replace('\\', '/');
        var absolute = root.StartsWith('/');
        var parts = root.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").Concat(segments);
        var host = FileTransfers.HostName(Host);
        var authority = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        if (config.Port is { } port)
        {
            authority += ":" + port.ToString(CultureInfo.InvariantCulture);
        }

        return $"ftp://{authority}/{(absolute ? "%2F" : "")}{string.Join('/', parts.Select(Uri.EscapeDataString))}";
    }

    /// <summary>curl's settings, one per line, as <c>curl --config -</c> reads them.</summary>
    internal List<string> Settings(string url)
    {
        List<string> settings = ["silent", "show-error", "connect-timeout = 20", $"url = {Value(url)}"];
        if (Secure)
        {
            settings.Add("ssl-reqd");
            if (!string.IsNullOrWhiteSpace(config.CaCertificateFile))
            {
                settings.Add($"cacert = {Value(config.CaCertificateFile)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(config.UserName))
        {
            var password = Secrets.Resolve(config.Password, context.PasswordEnvVar)
                           ?? throw new InvalidOperationException(
                               $"{context.Setting}.userName is set but no password was found ({context.Setting}.password or {context.PasswordEnvVar}).");
            settings.Add($"user = {Value(config.UserName + ":" + password)}");
        }

        return settings;
    }

    private Task<ProcessResult> RunAsync(List<string> settings, string tag, TimeSpan timeout, CancellationToken ct)
        => processes.RunAsync(new ProcessSpec("curl", ["--config", "-"])
        {
            Stdin = string.Join('\n', settings) + "\n", Log = logger, LogTag = tag, Timeout = timeout
        }, ct);

    /// <summary>curl's first error line: what follows it is advice about certificates in general.</summary>
    private static string Message(ProcessResult result)
        => result.ErrorOrOutput.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0)
           ?? $"curl exit code {result.ExitCode}";

    private static bool UnsafeForCommand(string name) => name.IndexOfAny(['\r', '\n']) >= 0;

    /// <summary>A quoted value for a curl config file, where \ and " are escaped.</summary>
    internal static string Value(string value)
    {
        if (value.IndexOfAny(['\r', '\n']) >= 0)
        {
            throw new InvalidOperationException("A curl setting can't hold a line break.");
        }

        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}
