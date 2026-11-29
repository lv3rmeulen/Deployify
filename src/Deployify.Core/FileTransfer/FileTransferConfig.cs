using System.Text.Json.Serialization;

namespace Deployify.Core.FileTransfer;

/// <summary>
/// How the host and IIS targets copy a release's package to a server, stored under
/// <c>files</c> in the target's settings (<c>host.files</c>, <c>iis.files</c>). The target still
/// runs every command over its own connection (SSH or PowerShell remoting); this only replaces
/// the copy. Every method except <see cref="FileTransferMethod.Session"/> uploads the package as
/// one archive to <c>{root}/{service}/incoming</c>, which the target unpacks on the server.
/// </summary>
public sealed class FileTransferConfig
{
    /// <summary>How to copy the package. Defaults to the target's own connection.</summary>
    public FileTransferMethod Method { get; set; } = FileTransferMethod.Session;

    /// <summary>
    /// Server to upload to, when it isn't the machine being deployed to (an FTP front end, a file
    /// server). <c>{host}</c> stands for the machine being deployed to. Defaults to that machine.
    /// </summary>
    public string? Host { get; set; }

    /// <summary>Port. Null uses the method's default (22 for SFTP, 21 for FTP and FTPS).</summary>
    public int? Port { get; set; }

    /// <summary>
    /// User to upload as. SFTP defaults to the target's own user name; FTP and FTPS log in
    /// anonymously without one.
    /// </summary>
    public string? UserName { get; set; }

    /// <summary>
    /// FTP and FTPS: password for <see cref="UserName"/>. Use an <c>env:NAME</c> reference;
    /// defaults to <c>HOST_FILES_PASSWORD</c> or <c>IIS_FILES_PASSWORD</c>. SFTP uses key
    /// authentication (<see cref="KeyFilePath"/>).
    /// </summary>
    public string? Password { get; set; }

    /// <summary>SFTP: private key file. Defaults to the target's own key file, then the SSH client's own lookup.</summary>
    public string? KeyFilePath { get; set; }

    /// <summary>
    /// Where the target's root folder (<c>host.root</c>, <c>iis.sitesRoot</c>) is, as the upload
    /// sees it. For FTP and FTPS, a path from the login folder, or from the server's top with a
    /// leading <c>/</c>; for <see cref="FileTransferMethod.Share"/>, a UNC path or a folder on this
    /// machine (<c>{host}</c> allowed, e.g. <c>\\{host}\deployify$</c>). SFTP defaults to the root
    /// itself (<c>/C:/deployify</c> for <c>C:\deployify</c>); the others need it set.
    /// </summary>
    public string? Root { get; set; }

    /// <summary>
    /// FTPS: a PEM file with the certificate authority to trust for the server's certificate,
    /// for servers with a private or self-signed certificate. Defaults to the system's trust store.
    /// </summary>
    public string? CaCertificateFile { get; set; }

    /// <summary>
    /// Allows <see cref="FileTransferMethod.Ftp"/>, which sends the password and the package
    /// unencrypted. Deployify warns on every deploy that uses it.
    /// </summary>
    public bool AllowInsecure { get; set; }

    /// <summary>True when the package goes over the target's own connection.</summary>
    [JsonIgnore]
    public bool UsesSession => Method == FileTransferMethod.Session;
}

public enum FileTransferMethod
{
    /// <summary>The target's own connection: scp for Linux hosts, PowerShell remoting for Windows.</summary>
    Session,

    /// <summary>SFTP, with the OpenSSH <c>sftp</c> client and key authentication.</summary>
    Sftp,

    /// <summary>FTP over explicit TLS, with <c>curl</c>.</summary>
    Ftps,

    /// <summary>Plain FTP, with <c>curl</c>. Unencrypted: needs <see cref="FileTransferConfig.AllowInsecure"/>.</summary>
    Ftp,

    /// <summary>A file copy to a network share or mounted folder (<see cref="FileTransferConfig.Root"/>).</summary>
    Share
}
