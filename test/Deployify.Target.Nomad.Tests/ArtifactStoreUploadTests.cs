using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Uploading a raw_exec artifact, and whether Nomad's clients can then download it.</summary>
public sealed class ArtifactStoreUploadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    // ── GCS ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Gcs_UploadsAsTheKeyFilesServiceAccount_WithoutTouchingTheUsersGcloudLogin()
    {
        using var dir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "sa.json"), "{}", TestContext.Current.CancellationToken);
        var runner = new FakeProcessRunner();
        string? configDuringRun = null;
        runner.When(s => s.Args.Contains("cp"), s =>
        {
            configDuringRun = s.Env!["CLOUDSDK_CONFIG"];
            Directory.Exists(configDuringRun).ShouldBeTrue();
            return new ProcessResult(0, "", "");
        });
        var store = new GcsArtifactStore(new ArtifactStoreConfig { GcsBucket = "b", GcsCredentialsFile = "sa.json" },
            new ListLogger(), runner, baseDirectory: dir.Path);

        var url = await store.UploadAsync("api", "v1", "/tmp/api.zip", TestContext.Current.CancellationToken);

        url.ShouldBe("gcs::https://storage.googleapis.com/b/api-v1.zip");
        runner.Calls.Count.ShouldBe(2);
        // gcloud doesn't read GOOGLE_APPLICATION_CREDENTIALS; the key is activated in a config folder of its own.
        runner.Calls[0].Args.ShouldBe(["auth", "activate-service-account", "--key-file", Path.Combine(dir.Path, "sa.json"), "--quiet"]);
        runner.Calls[0].Env!["CLOUDSDK_CONFIG"].ShouldBe(configDuringRun);
        runner.Calls[1].Args.ShouldBe(["storage", "cp", "/tmp/api.zip", "gs://b/api-v1.zip"]);
        runner.Calls.ShouldAllBe(c => !c.Env!.ContainsKey("GOOGLE_APPLICATION_CREDENTIALS"));
        Directory.Exists(configDuringRun).ShouldBeFalse();
    }

    [Fact]
    public async Task Gcs_WithoutAKeyFile_UsesGcloudsOwnLogin()
    {
        var runner = new FakeProcessRunner();
        var store = new GcsArtifactStore(new ArtifactStoreConfig { GcsBucket = "b", GcsPrefix = "apps/" }, new ListLogger(), runner);

        await store.UploadAsync("api", "v1", "/tmp/api.zip", TestContext.Current.CancellationToken);

        runner.Calls.Single().Args.ShouldBe(["storage", "cp", "/tmp/api.zip", "gs://b/apps/api-v1.zip"]);
        runner.Calls.Single().Env.ShouldBeNull();
    }

    [Fact]
    public async Task Gcs_AMissingKeyFile_IsAnError()
    {
        using var dir = new TempDir();
        var store = new GcsArtifactStore(new ArtifactStoreConfig { GcsBucket = "b", GcsCredentialsFile = "missing.json" },
            new ListLogger(), new FakeProcessRunner(), baseDirectory: dir.Path);

        (await Should.ThrowAsync<InvalidOperationException>(() => store.UploadAsync("api", "v1", "/tmp/api.zip",
            TestContext.Current.CancellationToken))).Message.ShouldContain("missing.json");
    }

    // ── Azure ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Azure_GivesNomadAReadOnlySasForTheBlob_SignedWithTheAccountKey()
    {
        var runner = new FakeProcessRunner().When(["generate-sas"],
            new ProcessResult(0, "https://acct.blob.core.windows.net/c/api-v1.zip?sv=2022&sp=r&sig=abc\n", ""));
        var logger = new ListLogger();
        var store = new AzureBlobArtifactStore(new ArtifactStoreConfig
        {
            AzureStorageAccount = "acct", AzureContainer = "c", AzureConnectionString = "DefaultEndpointsProtocol=https;AccountKey=k"
        }, logger, runner, new FixedTime(Now));

        var url = await store.UploadAsync("api", "v1", "/tmp/api.zip", TestContext.Current.CancellationToken);

        url.ShouldBe("https://acct.blob.core.windows.net/c/api-v1.zip?sv=2022&sp=r&sig=abc");
        var sas = runner.Single("generate-sas");
        sas.Args.ShouldContain("--full-uri");
        sas.Args.ShouldContain("--https-only");
        Value(sas, "--permissions").ShouldBe("r");
        Value(sas, "--expiry").ShouldBe("2027-12-19T10:00Z");
        sas.Args.ShouldNotContain("--as-user");
        sas.Env!["AZURE_STORAGE_CONNECTION_STRING"].ShouldNotBeNull();
        // The SAS is a credential: it isn't logged.
        logger.Messages.ShouldNotContain(m => m.Contains("sig="));
    }

    [Fact]
    public async Task Azure_SignedWithAnAzLogin_TheSasLastsAtMostSevenDays()
    {
        var runner = new FakeProcessRunner().When(["generate-sas"], new ProcessResult(0, "https://x/c/api-v1.zip?sig=a", ""));
        var logger = new ListLogger();
        var store = new AzureBlobArtifactStore(new ArtifactStoreConfig { AzureStorageAccount = "acct", AzureContainer = "c" },
            logger, runner, new FixedTime(Now));

        await store.UploadAsync("api", "v1", "/tmp/api.zip", TestContext.Current.CancellationToken);

        var sas = runner.Single("generate-sas");
        sas.Args.ShouldContain("--as-user");
        Value(sas, "--auth-mode").ShouldBe("login");
        Value(sas, "--expiry").ShouldBe("2026-12-26T10:00Z");
        logger.Warnings.ShouldContain(w => w.Contains("at most 7 days"));
    }

    [Fact]
    public async Task Azure_WithoutASas_GivesThePlainUrl_ForAPublicContainer()
    {
        var runner = new FakeProcessRunner().When(["blob", "url"], new ProcessResult(0, "https://x/c/api-v1.zip\n", ""));
        var store = new AzureBlobArtifactStore(new ArtifactStoreConfig
        {
            AzureStorageAccount = "acct", AzureContainer = "c", AzureSasExpiryDays = 0
        }, new ListLogger(), runner, new FixedTime(Now));

        (await store.UploadAsync("api", "v1", "/tmp/api.zip", TestContext.Current.CancellationToken)).ShouldBe("https://x/c/api-v1.zip");
        runner.Calls.ShouldNotContain(c => c.Args.Contains("generate-sas"));
    }

    // ── HTTP stores: can Nomad download it? ─────────────────────────────────

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task Nexus_WarnsWhenAnAnonymousDownloadIsTurnedDown(HttpStatusCode anonymous, bool warns)
    {
        using var zip = new TempDir();
        var path = Path.Combine(zip.Path, "api.zip");
        await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.Current.CancellationToken);
        var server = new FakeRepository(anonymous);
        var logger = new ListLogger();
        var store = new NexusArtifactStore(new ArtifactStoreConfig
        {
            NexusUrl = "https://nexus.example", NexusRepository = "raw", NexusUsername = "u", NexusPassword = "p"
        }, logger, server);

        var url = await store.UploadAsync("api", "v1", path, TestContext.Current.CancellationToken);

        url.ShouldBe("https://nexus.example/repository/raw/api/api-v1.zip");
        server.Requests.ShouldBe([("PUT", url, true), ("HEAD", url, false)]);
        if (warns)
        {
            logger.Warnings.Single().ShouldContain(".netrc entry for nexus.example");
        }
        else
        {
            logger.Warnings.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Artifactory_AndPlainHttp_AreCheckedToo()
    {
        using var zip = new TempDir();
        var path = Path.Combine(zip.Path, "api.zip");
        await File.WriteAllBytesAsync(path, [1], TestContext.Current.CancellationToken);
        var logger = new ListLogger();

        await new ArtifactoryArtifactStore(new ArtifactStoreConfig
        {
            ArtifactoryUrl = "https://jf.example/artifactory", ArtifactoryRepository = "generic", ArtifactoryToken = "t"
        }, logger, new FakeRepository(HttpStatusCode.Unauthorized)).UploadAsync("api", "v1", path, TestContext.Current.CancellationToken);
        await new HttpArtifactStore(new ArtifactStoreConfig { HttpBaseUrl = "https://files.example/apps", HttpToken = "t" },
            logger, new FakeRepository(HttpStatusCode.Forbidden)).UploadAsync("api", "v1", path, TestContext.Current.CancellationToken);

        logger.Warnings.Count.ShouldBe(2);
        logger.Warnings[0].ShouldContain("jf.example");
        logger.Warnings[1].ShouldContain("files.example");
    }

    private static string Value(ProcessSpec spec, string flag) => spec.Args[spec.Args.ToList().IndexOf(flag) + 1];

    /// <summary>A repository that takes authenticated uploads and answers anonymous HEADs with a set status.</summary>
    private sealed class FakeRepository(HttpStatusCode anonymous) : HttpMessageHandler
    {
        public List<(string Method, string Url, bool Authenticated)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var authenticated = request.Headers.Authorization is not null;
            Requests.Add((request.Method.Method, request.RequestUri!.ToString(), authenticated));
            var status = request.Method == HttpMethod.Put ? HttpStatusCode.Created
                : authenticated ? HttpStatusCode.OK : anonymous;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Messages.Add(message);
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(message);
            }
        }
    }
}
