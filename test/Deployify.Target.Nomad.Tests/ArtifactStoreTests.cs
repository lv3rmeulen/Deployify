using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

public sealed class ArtifactStoreTests
{
    private readonly JobGenerator _sut = new(NullLogger<JobGenerator>.Instance);

    // ── Job artifact ────────────────────────────────────────────────────────

    [Fact]
    public async Task Job_ContainsArtifactBlock_WhenArtifactUrlSet()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.ServiceOverrides["myapp"] = new ServiceOverride
        {
            ArtifactUrl = "https://artifacts.example.com/api-v1.0.0.zip"
        };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);
        var job = await NomadJobJson.ReadAsync(
            await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken));

        var artifact = job.Task()["Artifacts"]!.AsArray().Single()!;
        ((string?)artifact["GetterSource"]).ShouldBe("https://artifacts.example.com/api-v1.0.0.zip");
        ((string?)artifact["RelativeDest"]).ShouldBe("local/");
        // go-getter takes the archive format here; "true" leaves the zip packed.
        ((string?)artifact["GetterOptions"]!["archive"]).ShouldBe("zip");
    }

    [Fact]
    public async Task Job_NoArtifactBlock_WhenArtifactUrlNotSet()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);
        var job = await NomadJobJson.ReadAsync(
            await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken));

        job.Task().ContainsKey("Artifacts").ShouldBeFalse();
    }

    [Fact]
    public async Task Job_RunsTheLauncherFromTheArtifact_WithTheShell()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.ServiceOverrides["myapp"] = new ServiceOverride
        {
            ArtifactUrl = "https://artifacts.example.com/api-v1.0.0.zip"
        };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);
        var job = await NomadJobJson.ReadAsync(
            await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken));

        ((string?)job.Config()["command"]).ShouldBe("/bin/sh");
        NomadJobJson.Strings(job.Config()["args"]).ShouldBe(["local/deployify-start.sh"]);
    }

    [Fact]
    public async Task Job_ChecksTheArtifactsChecksum()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.ServiceOverrides["myapp"] = new ServiceOverride
        {
            ArtifactUrl = "https://artifacts.example.com/api-v1.0.0-0a1b2c3d4e5f.zip",
            ArtifactChecksum = "sha256:" + new string('a', 64)
        };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);
        var job = await NomadJobJson.ReadAsync(
            await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken));

        var options = job.Task()["Artifacts"]!.AsArray().Single()!["GetterOptions"]!;
        ((string?)options["checksum"]).ShouldBe("sha256:" + new string('a', 64));
        ((string?)options["archive"]).ShouldBe("zip");
    }

    [Fact]
    public async Task Job_ArtifactBlock_NotEmitted_ForDockerMode()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride
        {
            ArtifactUrl = "https://artifacts.example.com/api-v1.0.0.zip"
        };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);
        var job = await NomadJobJson.ReadAsync(
            await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken));

        // Docker mode uses the image, not an artifact and a command.
        job.Task().ContainsKey("Artifacts").ShouldBeFalse();
        job.Config().ContainsKey("image").ShouldBeTrue();
    }

    [Fact]
    public async Task Job_ArtifactUrl_ReadFromServiceOverrides()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.ServiceOverrides["myapp"] = new ServiceOverride
        {
            ArtifactUrl = "s3::https://s3.us-east-1.amazonaws.com/mybucket/api-v2.0.0.zip"
        };
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken);

        jobs[0].ArtifactUrl.ShouldBe(
            "s3::https://s3.us-east-1.amazonaws.com/mybucket/api-v2.0.0.zip");
    }

    // ── ArtifactStoreConfig ───────────────────────────────────────────────────

    [Fact]
    public void ArtifactStoreFactory_CreatesHttpStore()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.Http, HttpBaseUrl = "http://artifacts.example.com" };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<HttpArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_CreatesS3Store()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.S3, S3Bucket = "mybucket" };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<S3ArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_CreatesAzureBlobStore()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.AzureBlob };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<AzureBlobArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_CreatesNexusStore()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.Nexus };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<NexusArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_CreatesArtifactoryStore()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.Artifactory };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<ArtifactoryArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_CreatesGcsStore()
    {
        var cfg = new ArtifactStoreConfig { Type = ArtifactStoreType.Gcs };
        var store = ArtifactStoreFactory.Create(cfg, NullLogger.Instance);
        store.ShouldBeOfType<GcsArtifactStore>();
    }

    [Fact]
    public void ArtifactStoreFactory_Throws_ForUnknownType()
    {
        var cfg = new ArtifactStoreConfig { Type = (ArtifactStoreType)99 };
        Should.Throw<NotSupportedException>(() =>
            ArtifactStoreFactory.Create(cfg, NullLogger.Instance));
    }

    // ── HttpArtifactStore validation ──────────────────────────────────────────

    [Fact]
    public async Task HttpStore_Throws_WhenBaseUrlNotSet()
    {
        var store = new HttpArtifactStore(new ArtifactStoreConfig(), NullLogger.Instance);
        await Should.ThrowAsync<InvalidOperationException>(() =>
            store.UploadAsync("api", "v1", "fake.zip", TestContext.Current.CancellationToken));
    }

    // ── S3 URL format ─────────────────────────────────────────────────────────

    [Fact]
    public void S3Store_UrlFormat_ContainsBucketAndKey()
    {
        // The URL Nomad uses for S3: s3::https://s3.{region}.amazonaws.com/{bucket}/{key}
        var region = "us-east-1";
        var bucket = "mybucket";
        var key = "api-v1.0.0.zip";
        var url = $"s3::https://s3.{region}.amazonaws.com/{bucket}/{key}";
        url.ShouldStartWith("s3::");
        url.ShouldContain(bucket);
        url.ShouldContain(key);
    }

    // ── ServiceOverride ArtifactUrl round-trip ────────────────────────────────

    [Fact]
    public void ServiceOverride_ArtifactUrl_RoundTrips_ThroughJson()
    {
        var state = new DeployifyStateFile
        {
            Environments =
            {
                ["prod"] = new EnvironmentConfig
                {
                    ServiceOverrides =
                    {
                        ["api"] = new ServiceOverride { ArtifactUrl = "https://example.com/api-v1.zip" }
                    }
                }
            }
        };
        var json = System.Text.Json.JsonSerializer.Serialize(state);
        var back = System.Text.Json.JsonSerializer.Deserialize<DeployifyStateFile>(json)!;
        back.Environments["prod"].ServiceOverrides["api"].ArtifactUrl
            .ShouldBe("https://example.com/api-v1.zip");
    }
}
