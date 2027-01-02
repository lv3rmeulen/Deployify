using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;

namespace Deployify.Target.OpenShift;

/// <summary>
/// The kubeconfig Deployify writes to log in to an OpenShift API server with a bearer token, the
/// way <c>oc login --token</c> would, but in a file of its own so ~/.kube/config is left alone.
/// </summary>
internal static class OpenShiftKubeconfig
{
    /// <summary>The kubeconfig's only context.</summary>
    public const string ContextName = "deployify-openshift";

    /// <summary>The folder of the kubeconfigs Deployify writes when openshift.kubeconfigPath is unset.</summary>
    public static string DefaultDirectory()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Path.GetTempPath();
        }

        return Path.Combine(root, "deployify", "openshift");
    }

    /// <summary>
    /// Where a kubeconfig is kept unless openshift.kubeconfigPath says otherwise:
    /// <c>{server}-{fingerprint}-{process id}.kubeconfig</c>. The fingerprint of the content (server,
    /// token and TLS settings) keeps environments that log in to one server with different tokens in
    /// different files, so one can't run as the other. The process ID gives every run a file of its
    /// own, which it deletes when it ends (see <see cref="Deployify.Target.Kubernetes.KubeconfigFiles"/>) without pulling
    /// it from under another run.
    /// </summary>
    public static string DefaultPath(string server, string content)
        => Path.Combine(DefaultDirectory(), $"{Sanitize(server)}-{Fingerprint(content)}-{Environment.ProcessId}.kubeconfig");

    /// <summary>
    /// The first 64 bits of the content's SHA-256, as 16 hex digits. The content holds a bearer
    /// token, which is far too long and random for this to be turned back into it.
    /// </summary>
    internal static string Fingerprint(string content)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content.ReplaceLineEndings("\n"))), 0, 8);

    /// <summary>The server URL as a file name: <c>https://api.c.example.com:6443</c> → <c>api.c.example.com_6443</c>.</summary>
    internal static string Sanitize(string server)
    {
        var value = server.Trim();
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            value = value[(scheme + 3)..];
        }

        var chars = value.TrimEnd('/').ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(chars[i]) && chars[i] is not '-' and not '_' and not '.')
            {
                chars[i] = '_';
            }
        }

        return new string(chars);
    }

    public static string Render(string server, string token, string? certificateAuthority, bool insecureSkipTlsVerify)
    {
        // JSON string literals are valid YAML double-quoted scalars, so no value can break the file.
        static string Q(string value) => JsonSerializer.Serialize(value);

        var cluster = new StringBuilder($"    server: {Q(server.Trim())}\n");
        if (insecureSkipTlsVerify)
        {
            cluster.Append("    insecure-skip-tls-verify: true\n");
        }
        else if (!string.IsNullOrWhiteSpace(certificateAuthority))
        {
            cluster.Append($"    certificate-authority: {Q(Path.GetFullPath(certificateAuthority))}\n");
        }

        return $"""
            apiVersion: v1
            kind: Config
            clusters:
            - name: openshift
              cluster:
            {cluster}users:
            - name: deployify
              user:
                token: {Q(token)}
            contexts:
            - name: {ContextName}
              context:
                cluster: openshift
                user: deployify
            current-context: {ContextName}

            """;
    }

    /// <summary>Writes the kubeconfig, readable and writable by its owner only (it holds the token), replaced atomically.</summary>
    public static async Task WriteAsync(string path, string content, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(content.ReplaceLineEndings("\n")), ct);
            }

            await FileReplace.ReplaceAsync(temp, path, ct);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
