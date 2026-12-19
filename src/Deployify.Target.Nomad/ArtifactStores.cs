using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// Creates the appropriate <see cref="IArtifactStore"/> for a given <see cref="ArtifactStoreConfig"/>.
/// </summary>
public static class ArtifactStoreFactory
{
    /// <param name="baseDirectory">The folder of deployify-state.json, which a relative key file path is in.</param>
    public static IArtifactStore Create(ArtifactStoreConfig config, ILogger logger, string? baseDirectory = null)
        => config.Type switch
        {
            ArtifactStoreType.S3 => new S3ArtifactStore(config, logger),
            ArtifactStoreType.AzureBlob => new AzureBlobArtifactStore(config, logger),
            ArtifactStoreType.Http => new HttpArtifactStore(config, logger),
            ArtifactStoreType.Nexus => new NexusArtifactStore(config, logger),
            ArtifactStoreType.Artifactory => new ArtifactoryArtifactStore(config, logger),
            ArtifactStoreType.Gcs => new GcsArtifactStore(config, logger, baseDirectory: baseDirectory),
            _ => throw new NotSupportedException($"Artifact store type '{config.Type}' is not supported.")
        };
}

// ── HTTP ──────────────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts via HTTP PUT to a plain file server.
/// Artifacts are PUT to {HttpBaseUrl}/{name}-{version}.zip.
/// </summary>
public sealed class HttpArtifactStore(ArtifactStoreConfig config, ILogger logger, HttpMessageHandler? handler = null) : IArtifactStore
{
    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.HttpBaseUrl))
        {
            throw new InvalidOperationException("HttpBaseUrl must be set for Http artifact store.");
        }

        var fileName = $"{serviceName}-{version}.zip";
        var url = $"{config.HttpBaseUrl.TrimEnd('/')}/{fileName}";

        logger.LogInformation("Uploading {Service} artifact to {Url}...", serviceName, url);

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        if (!string.IsNullOrEmpty(Secrets.Resolve(config.HttpToken)))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secrets.Resolve(config.HttpToken));
        }

        using var content = new StreamContent(File.OpenRead(zipPath));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        var response = await http.PutAsync(url, content, ct);
        response.EnsureSuccessStatusCode();

        logger.LogInformation("Uploaded {Service} → {Url}", serviceName, url);
        await ArtifactDownloadCheck.WarnIfPrivateAsync(serviceName, url, logger, handler, ct);
        return url;
    }
}

// ── S3 ────────────────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts to an AWS S3 bucket using the AWS CLI.
/// Uses the AWS CLI so no SDK dependency is needed — credential chain is handled by aws-cli.
/// </summary>
public sealed class S3ArtifactStore(ArtifactStoreConfig config, ILogger logger, IProcessRunner? runner = null) : IArtifactStore
{
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.S3Bucket))
        {
            throw new InvalidOperationException("S3Bucket must be set for S3 artifact store.");
        }

        var prefix = string.IsNullOrEmpty(config.S3Prefix) ? string.Empty : $"{config.S3Prefix.TrimEnd('/')}/";
        var key = $"{prefix}{serviceName}-{version}.zip";
        var s3Uri = $"s3://{config.S3Bucket}/{key}";

        logger.LogInformation("Uploading {Service} artifact to {S3Uri}...", serviceName, s3Uri);

        List<string> args = ["s3", "cp", zipPath, s3Uri];
        if (!string.IsNullOrEmpty(config.S3AwsProfile))
        {
            args.AddRange(["--profile", config.S3AwsProfile]);
        }

        if (!string.IsNullOrEmpty(config.S3Region))
        {
            args.AddRange(["--region", config.S3Region]);
        }

        (await _runner.RunAsync(new ProcessSpec("aws", args) { Log = logger }, ct)).EnsureSuccess("aws s3 cp");

        // Return go-getter compatible S3 URL for Nomad
        var region = config.S3Region ?? "us-east-1";
        var httpsUrl = $"s3::https://s3.{region}.amazonaws.com/{config.S3Bucket}/{key}";

        logger.LogInformation("Uploaded {Service} → {Url}", serviceName, httpsUrl);
        return httpsUrl;
    }
}

// ── Azure Blob ────────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts to Azure Blob Storage using the Azure CLI.
/// </summary>
public sealed class AzureBlobArtifactStore(
    ArtifactStoreConfig config, ILogger logger, IProcessRunner? runner = null, TimeProvider? time = null) : IArtifactStore
{
    /// <summary>How long a SAS lasts by default: a job downloads its artifact again whenever an allocation is placed.</summary>
    public const int DefaultSasDays = 365;

    /// <summary>The longest a user delegation SAS (signed with an az login) may last.</summary>
    public const int UserDelegationSasMaxDays = 7;

    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.AzureStorageAccount) || string.IsNullOrEmpty(config.AzureContainer))
        {
            throw new InvalidOperationException("AzureStorageAccount and AzureContainer must be set for AzureBlob artifact store.");
        }

        var blobName = $"{serviceName}-{version}.zip";
        // A connection string holds the account key, so it goes through the environment
        // (which az reads), not the command line, where any process listing would show it.
        var connectionString = Secrets.Resolve(config.AzureConnectionString);
        List<string> auth = string.IsNullOrEmpty(connectionString)
            ? ["--account-name", config.AzureStorageAccount, "--auth-mode", "login"]
            : [];
        var env = string.IsNullOrEmpty(connectionString)
            ? null
            : new Dictionary<string, string?> { ["AZURE_STORAGE_CONNECTION_STRING"] = connectionString };

        logger.LogInformation("Uploading {Service} artifact to Azure Blob {Container}/{Blob}...",
            serviceName, config.AzureContainer, blobName);

        (await _runner.RunAsync(new ProcessSpec("az",
        [
            "storage", "blob", "upload", "--file", zipPath, "--container-name", config.AzureContainer,
            "--name", blobName, .. auth, "--overwrite"
        ]) { Env = env, Log = logger }, ct)).EnsureSuccess("az storage blob upload");

        // Nomad downloads the blob without Azure credentials, so the URL carries a read-only SAS for
        // this one blob, unless azureSasExpiryDays is 0 (a container that allows anonymous reads).
        var days = config.AzureSasExpiryDays ?? DefaultSasDays;
        string output;
        if (days <= 0)
        {
            output = (await _runner.RunAsync(new ProcessSpec("az",
            [
                "storage", "blob", "url", "--container-name", config.AzureContainer,
                "--name", blobName, .. auth, "--output", "tsv"
            ]) { Env = env }, ct)).EnsureSuccess("az storage blob url").Stdout;
        }
        else
        {
            if (string.IsNullOrEmpty(connectionString) && days > UserDelegationSasMaxDays)
            {
                logger.LogWarning(
                    "{Service}: signed with your Azure login, the download link lasts at most {Max} days (not {Days}); after that " +
                    "Nomad can't place the job on a new allocation until it is packaged again. Set azureConnectionString " +
                    "to sign with the account key instead.", serviceName, UserDelegationSasMaxDays, days);
                days = UserDelegationSasMaxDays;
            }

            var expiry = _time.GetUtcNow().AddDays(days).ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture);
            List<string> signer = string.IsNullOrEmpty(connectionString) ? [.. auth, "--as-user"] : [];
            output = (await _runner.RunAsync(new ProcessSpec("az",
            [
                "storage", "blob", "generate-sas", "--container-name", config.AzureContainer, "--name", blobName,
                "--permissions", "r", "--expiry", expiry, "--https-only", "--full-uri", .. signer, "--output", "tsv"
            ]) { Env = env }, ct)).EnsureSuccess("az storage blob generate-sas").Stdout;
        }

        var url = output.Trim();
        // The SAS is a credential: the log gets the URL without it.
        logger.LogInformation("Uploaded {Service} → {Url}", serviceName, url.Split('?')[0]);
        return url;
    }
}

// ── Nexus ─────────────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts to a Sonatype Nexus raw repository via HTTP PUT.
/// </summary>
public sealed class NexusArtifactStore(ArtifactStoreConfig config, ILogger logger, HttpMessageHandler? handler = null) : IArtifactStore
{
    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.NexusUrl) || string.IsNullOrEmpty(config.NexusRepository))
        {
            throw new InvalidOperationException("NexusUrl and NexusRepository must be set for Nexus artifact store.");
        }

        var fileName = $"{serviceName}-{version}.zip";
        var url = $"{config.NexusUrl.TrimEnd('/')}/repository/{config.NexusRepository}/{serviceName}/{fileName}";

        logger.LogInformation("Uploading {Service} artifact to Nexus {Url}...", serviceName, url);

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        if (!string.IsNullOrEmpty(config.NexusUsername) && !string.IsNullOrEmpty(Secrets.Resolve(config.NexusPassword)))
        {
            var credentials = Convert.ToBase64String(
                Encoding.UTF8.GetBytes($"{config.NexusUsername}:{Secrets.Resolve(config.NexusPassword)}"));
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }

        using var content = new StreamContent(File.OpenRead(zipPath));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        var response = await http.PutAsync(url, content, ct);
        response.EnsureSuccessStatusCode();

        logger.LogInformation("Uploaded {Service} → {Url}", serviceName, url);
        await ArtifactDownloadCheck.WarnIfPrivateAsync(serviceName, url, logger, handler, ct);
        return url;
    }
}

// ── Artifactory ───────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts to JFrog Artifactory via the REST API.
/// </summary>
public sealed class ArtifactoryArtifactStore(ArtifactStoreConfig config, ILogger logger, HttpMessageHandler? handler = null)
    : IArtifactStore
{
    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.ArtifactoryUrl) || string.IsNullOrEmpty(config.ArtifactoryRepository))
        {
            throw new InvalidOperationException("ArtifactoryUrl and ArtifactoryRepository must be set for Artifactory artifact store.");
        }

        var fileName = $"{serviceName}-{version}.zip";
        var url = $"{config.ArtifactoryUrl.TrimEnd('/')}/{config.ArtifactoryRepository}/{serviceName}/{fileName}";

        logger.LogInformation("Uploading {Service} artifact to Artifactory {Url}...", serviceName, url);

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        if (!string.IsNullOrEmpty(Secrets.Resolve(config.ArtifactoryToken)))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secrets.Resolve(config.ArtifactoryToken));
        }

        using var content = new StreamContent(File.OpenRead(zipPath));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        var response = await http.PutAsync(url, content, ct);
        response.EnsureSuccessStatusCode();

        logger.LogInformation("Uploaded {Service} → {Url}", serviceName, url);
        await ArtifactDownloadCheck.WarnIfPrivateAsync(serviceName, url, logger, handler, ct);
        return url;
    }
}

// ── GCS ───────────────────────────────────────────────────────────────────────

/// <summary>
/// Uploads artifacts to Google Cloud Storage using the gcloud CLI.
/// </summary>
public sealed class GcsArtifactStore(
    ArtifactStoreConfig config, ILogger logger, IProcessRunner? runner = null, string? baseDirectory = null) : IArtifactStore
{
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    public async Task<string> UploadAsync(string serviceName, string version, string zipPath, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(config.GcsBucket))
        {
            throw new InvalidOperationException("GcsBucket must be set for GCS artifact store.");
        }

        var prefix = string.IsNullOrEmpty(config.GcsPrefix) ? string.Empty : $"{config.GcsPrefix.TrimEnd('/')}/";
        var objectName = $"{prefix}{serviceName}-{version}.zip";
        var gcsUri = $"gs://{config.GcsBucket}/{objectName}";
        var keyFile = string.IsNullOrEmpty(config.GcsCredentialsFile)
            ? null
            : Path.GetFullPath(Path.Combine(baseDirectory ?? Directory.GetCurrentDirectory(), config.GcsCredentialsFile));
        if (keyFile is not null && !File.Exists(keyFile))
        {
            throw new InvalidOperationException($"The GCS credentials file '{keyFile}' doesn't exist.");
        }

        logger.LogInformation("Uploading {Service} artifact to GCS {Uri}...", serviceName, gcsUri);

        // gcloud doesn't read GOOGLE_APPLICATION_CREDENTIALS (only client libraries do), so it would
        // upload as whichever account it is logged in as. With a key file, the service account is
        // activated in a configuration folder of its own, which leaves the user's gcloud login alone.
        string? gcloudConfig = null;
        try
        {
            Dictionary<string, string?>? env = null;
            if (keyFile is not null)
            {
                gcloudConfig = Directory.CreateTempSubdirectory("deployify-gcloud-").FullName;
                env = new Dictionary<string, string?> { ["CLOUDSDK_CONFIG"] = gcloudConfig };
                (await _runner.RunAsync(new ProcessSpec("gcloud",
                        ["auth", "activate-service-account", "--key-file", keyFile, "--quiet"]) { Env = env, Log = logger }, ct))
                    .EnsureSuccess("gcloud auth activate-service-account");
            }

            (await _runner.RunAsync(new ProcessSpec("gcloud", ["storage", "cp", zipPath, gcsUri]) { Env = env, Log = logger }, ct))
                .EnsureSuccess("gcloud storage cp");
        }
        finally
        {
            if (gcloudConfig is not null)
            {
                try
                {
                    Directory.Delete(gcloudConfig, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A leftover temp folder isn't worth failing the upload over.
                }
            }
        }

        // go-getter's GCS getter downloads with the Nomad client's own Google credentials
        // (GOOGLE_APPLICATION_CREDENTIALS or the instance's service account), not these.
        var downloadUrl = $"gcs::https://storage.googleapis.com/{config.GcsBucket}/{objectName}";

        logger.LogInformation("Uploaded {Service} → {Uri}", serviceName, downloadUrl);
        return downloadUrl;
    }
}

// ── Download check ────────────────────────────────────────────────────────────

/// <summary>
/// Nomad's clients download an artifact with go-getter, without the credentials Deployify uploaded
/// it with: anonymously, or with an entry for the host in the client's <c>.netrc</c> (which
/// go-getter reads). Deployify can't see the clients' <c>.netrc</c>, so it only warns when the
/// store turns an anonymous download down.
/// </summary>
public static class ArtifactDownloadCheck
{
    public static async Task WarnIfPrivateAsync(
        string serviceName, string url, ILogger logger, HttpMessageHandler? handler, CancellationToken ct)
    {
        try
        {
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(30);
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                logger.LogWarning(
                    "{Service}: the store turns down an anonymous download of {Url} ({Status}), and that is how " +
                    "Nomad's clients download it. Allow anonymous reads of the repository, or give each Nomad client " +
                    "a .netrc entry for {Host} (in the home folder of the user Nomad runs as, usually /root/.netrc); " +
                    "otherwise the job can't start.",
                    serviceName, url, (int)response.StatusCode, new Uri(url).Host);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not check whether {Url} can be downloaded anonymously.", url);
        }
    }
}
