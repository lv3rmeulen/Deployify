using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Nomad;

/// <summary>
/// How to reach a Nomad or Consul HTTP API over TLS: the CA to trust (a PEM file, or a folder of
/// them), a client certificate and key for clusters that verify clients (mTLS), the name to expect
/// on the server's certificate when it isn't the host in the address, and whether to skip
/// verification altogether.
/// </summary>
public sealed record ApiTls(
    string? CaCert = null,
    string? CaPath = null,
    string? ClientCert = null,
    string? ClientKey = null,
    string? ServerName = null,
    bool SkipVerify = false)
{
    public static readonly ApiTls None = new();

    public bool IsDefault => this == None;
}

/// <summary>
/// The address, region and TLS settings of the Nomad and Consul APIs, resolved like the
/// <c>nomad</c> and <c>consul</c> CLIs resolve them: a setting in deployify-state.json first, then
/// the CLIs' own environment variables (<c>NOMAD_ADDR</c>, <c>NOMAD_CACERT</c>, <c>CONSUL_HTTP_ADDR</c>…),
/// then the default.
/// </summary>
public static class ApiConnection
{
    public const string DefaultNomadAddress = "http://localhost:4646";
    public const string DefaultConsulAddress = "http://localhost:8500";

    /// <summary>The Nomad address: the setting, else <c>NOMAD_ADDR</c>, else localhost.</summary>
    public static string NomadAddress(string? configured, Func<string, string?>? env = null)
        => WithScheme(Pick(configured, "NOMAD_ADDR", env) ?? DefaultNomadAddress, https: false);

    /// <summary>The Nomad region: the setting, else <c>NOMAD_REGION</c>, else the answering server's.</summary>
    public static string? NomadRegion(string? configured, Func<string, string?>? env = null) => Pick(configured, "NOMAD_REGION", env);

    /// <summary>
    /// The Consul address: the setting, else <c>CONSUL_HTTP_ADDR</c> (which may leave out the
    /// scheme: then <c>CONSUL_HTTP_SSL=true</c> means https), else localhost.
    /// </summary>
    public static string ConsulAddress(string? configured, Func<string, string?>? env = null)
        => WithScheme(Pick(configured, "CONSUL_HTTP_ADDR", env) ?? DefaultConsulAddress, https: Flag("CONSUL_HTTP_SSL", env) == true);

    /// <summary>
    /// The Nomad TLS settings; a path in the state file is relative to the folder that holds it
    /// (<paramref name="baseDirectory"/>), one from an environment variable to the current folder.
    /// </summary>
    public static ApiTls NomadTls(
        string? caCert, string? caPath, string? clientCert, string? clientKey, string? serverName, bool? skipVerify,
        string? baseDirectory, Func<string, string?>? env = null)
        => new(
            PathSetting(caCert, "NOMAD_CACERT", baseDirectory, env),
            PathSetting(caPath, "NOMAD_CAPATH", baseDirectory, env),
            PathSetting(clientCert, "NOMAD_CLIENT_CERT", baseDirectory, env),
            PathSetting(clientKey, "NOMAD_CLIENT_KEY", baseDirectory, env),
            Pick(serverName, "NOMAD_TLS_SERVER_NAME", env),
            skipVerify ?? Flag("NOMAD_SKIP_VERIFY", env) ?? false);

    /// <summary>The Consul TLS settings, as <see cref="NomadTls"/>; <c>CONSUL_HTTP_SSL_VERIFY=false</c> skips verification.</summary>
    public static ApiTls ConsulTls(
        string? caCert, string? caPath, string? clientCert, string? clientKey, string? serverName, bool? skipVerify,
        string? baseDirectory, Func<string, string?>? env = null)
        => new(
            PathSetting(caCert, "CONSUL_CACERT", baseDirectory, env),
            PathSetting(caPath, "CONSUL_CAPATH", baseDirectory, env),
            PathSetting(clientCert, "CONSUL_CLIENT_CERT", baseDirectory, env),
            PathSetting(clientKey, "CONSUL_CLIENT_KEY", baseDirectory, env),
            Pick(serverName, "CONSUL_TLS_SERVER_NAME", env),
            skipVerify ?? (Flag("CONSUL_HTTP_SSL_VERIFY", env) is { } verify ? !verify : false));

    /// <summary>
    /// The handler for an API client with <paramref name="tls"/>. Throws, naming the file, when a
    /// certificate or key can't be read.
    /// </summary>
    public static HttpMessageHandler Handler(ApiTls tls, string? region = null)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (!tls.IsDefault)
        {
            var trusted = TrustedCertificates(tls);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors)
                => Verify(tls, trusted, certificate, chain, errors);
            if (ClientCertificate(tls) is { } client)
            {
                handler.SslOptions.ClientCertificates = [client];
            }
        }

        return region is null ? handler : new RegionHandler(region) { InnerHandler = handler };
    }

    /// <summary>
    /// Whether to accept the server's certificate: anything with <see cref="ApiTls.SkipVerify"/>;
    /// otherwise a certificate for <see cref="ApiTls.ServerName"/> (or the address's host) that
    /// chains to the given CA, or to the system's when no CA is given.
    /// </summary>
    internal static bool Verify(
        ApiTls tls, X509Certificate2Collection trusted, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (tls.SkipVerify)
        {
            return true;
        }

        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return false;
        }

        using var server = new X509Certificate2(certificate);
        if (tls.ServerName is { } name)
        {
            // Nomad's server certificates name server.<region>.nomad, not the address they're reached at.
            if (!server.MatchesHostname(name))
            {
                return false;
            }

            errors &= ~SslPolicyErrors.RemoteCertificateNameMismatch;
        }

        if (trusted.Count > 0 && errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.AddRange(trusted);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (chain is not null)
            {
                foreach (var element in chain.ChainElements)
                {
                    custom.ChainPolicy.ExtraStore.Add(element.Certificate);
                }
            }

            if (!custom.Build(server))
            {
                return false;
            }

            errors &= ~SslPolicyErrors.RemoteCertificateChainErrors;
        }

        return errors == SslPolicyErrors.None;
    }

    /// <summary>The CA certificates of <see cref="ApiTls.CaCert"/> and every PEM file in <see cref="ApiTls.CaPath"/>.</summary>
    internal static X509Certificate2Collection TrustedCertificates(ApiTls tls)
    {
        var trusted = new X509Certificate2Collection();
        var files = new List<string>();
        if (tls.CaCert is { } caCert)
        {
            files.Add(caCert);
        }

        if (tls.CaPath is { } caPath)
        {
            if (!Directory.Exists(caPath))
            {
                throw new InvalidOperationException($"The CA folder '{caPath}' doesn't exist.");
            }

            files.AddRange(Directory.GetFiles(caPath)
                .Where(f => f.EndsWith(".pem", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".crt", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal));
        }

        foreach (var file in files)
        {
            try
            {
                trusted.ImportFromPemFile(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                throw new InvalidOperationException($"Can't read the CA certificate '{file}': {ex.Message}", ex);
            }
        }

        return trusted;
    }

    /// <summary>The client certificate with its key, or null when none is set.</summary>
    internal static X509Certificate2? ClientCertificate(ApiTls tls)
    {
        if (tls.ClientCert is null)
        {
            if (tls.ClientKey is not null)
            {
                throw new InvalidOperationException($"A client key ('{tls.ClientKey}') is set without its client certificate.");
            }

            return null;
        }

        try
        {
            using var pem = X509Certificate2.CreateFromPemFile(tls.ClientCert, tls.ClientKey);
            // Windows' TLS stack can't use a key that only lives in memory; a PKCS#12 round trip gives it one.
            return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            throw new InvalidOperationException(
                $"Can't read the client certificate '{tls.ClientCert}'" + (tls.ClientKey is null ? "" : $" and key '{tls.ClientKey}'") +
                $": {ex.Message}", ex);
        }
    }

    private static string? Pick(string? configured, string variable, Func<string, string?>? env)
        => !string.IsNullOrWhiteSpace(configured) ? configured.Trim()
            : (env ?? Environment.GetEnvironmentVariable)(variable) is { Length: > 0 } fromEnv ? fromEnv.Trim() : null;

    private static string? PathSetting(string? configured, string variable, string? baseDirectory, Func<string, string?>? env)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), configured.Trim()));
        }

        return (env ?? Environment.GetEnvironmentVariable)(variable) is { Length: > 0 } fromEnv ? Path.GetFullPath(fromEnv.Trim()) : null;
    }

    /// <summary>A boolean environment variable as the HashiCorp CLIs read them (1/0, true/false, t/f), or null.</summary>
    private static bool? Flag(string variable, Func<string, string?>? env)
        => (env ?? Environment.GetEnvironmentVariable)(variable)?.Trim().ToLowerInvariant() switch
        {
            "1" or "t" or "true" or "yes" => true,
            "0" or "f" or "false" or "no" => false,
            _ => null
        };

    private static string WithScheme(string address, bool https)
        => address.Contains("://", StringComparison.Ordinal) ? address : $"{(https ? "https" : "http")}://{address}";

    /// <summary>Adds <c>region=</c> to every request, which Nomad forwards to that region's servers.</summary>
    private sealed class RegionHandler(string region) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri is { } uri)
            {
                var builder = new UriBuilder(uri);
                var query = builder.Query.TrimStart('?');
                if (!query.Split('&').Any(p => p.StartsWith("region=", StringComparison.Ordinal)))
                {
                    builder.Query = (query.Length > 0 ? query + "&" : "") + "region=" + Uri.EscapeDataString(region);
                    request.RequestUri = builder.Uri;
                }
            }

            return base.SendAsync(request, ct);
        }
    }
}
