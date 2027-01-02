using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>
/// Volumes and bind mounts on Compose: the AppHost's go where it asks, compose.volumes only declares,
/// and plan won't start a service on an empty volume while its data is somewhere else.
/// </summary>
public sealed class ComposeVolumeTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    /// <summary>Postgres with a named data volume, an unnamed volume and a read-only bind mount; an api without volumes.</summary>
    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>("""
        {
          "resources": {
            "pg": {
              "type": "container.v0",
              "image": "docker.io/library/postgres:17",
              "volumes": [
                { "name": "shop.apphost-3f2a1b-pg-data", "target": "/var/lib/postgresql/data", "readOnly": false },
                { "target": "/scratch", "readOnly": false }
              ],
              "bindMounts": [ { "source": "/srv/init", "target": "/docker-entrypoint-initdb.d", "readOnly": true } ]
            },
            "api": { "type": "container.v0", "image": "registry.example.com/api:1" }
          }
        }
        """)!;

    private static ComposeTargetConfig Cfg() => new() { ProjectName = "testproject", GenerateEnvFile = false, GenerateProfiles = false };

    private static async Task<string> MergedAsync(AspireManifest manifest, ComposeTargetConfig cfg, string dir)
    {
        var generator = new ComposeFileGenerator();
        var services = await generator.GenerateAsync(manifest, Fixtures.ComposeConfig(), cfg, Ct);
        return await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, dir, cfg, Ct), Ct);
    }

    [Fact]
    public async Task AppHostVolumes_AreMountedWhereTheAppHostSays()
    {
        var yaml = await MergedAsync(Manifest(), Cfg(), _dir.Path);

        yaml.ShouldContain("""
                  - type: volume
                    source: shop.apphost-3f2a1b-pg-data
                    target: /var/lib/postgresql/data
            """.ReplaceLineEndings("\n"));
        yaml.ShouldContain("  shop.apphost-3f2a1b-pg-data:\n");
    }

    /// <summary>A volume without a name still gets one, so its data survives a redeploy.</summary>
    [Fact]
    public async Task AnUnnamedVolume_GetsAStableName()
    {
        var yaml = await MergedAsync(Manifest(), Cfg(), _dir.Path);

        yaml.ShouldContain("source: pg-volume-2\n        target: /scratch");
        yaml.ShouldContain("  pg-volume-2:\n");
    }

    [Fact]
    public async Task AppHostBindMounts_AreMounted_ReadOnlyWhenAsked()
        => (await MergedAsync(Manifest(), Cfg(), _dir.Path)).ShouldContain(
            "- type: bind\n        source: /srv/init\n        target: /docker-entrypoint-initdb.d\n        read_only: true");

    /// <summary>Before, every volume in compose.volumes was mounted into every service at /data/{name}.</summary>
    [Fact]
    public async Task ConfiguredVolumes_AreDeclared_ButOnlyMountedWhereBindMountsSaySo()
    {
        var cfg = Cfg();
        cfg.Volumes = new() { ["uploads"] = "local" };
        cfg.BindMounts = new() { ["api"] = ["uploads:/app/uploads"] };

        var yaml = await MergedAsync(Manifest(), cfg, _dir.Path);

        yaml.ShouldNotContain("/data/");
        yaml.ShouldContain("- uploads:/app/uploads");
        yaml.ShouldContain("  uploads:\n    driver: local");
        yaml.Split("\n  api:")[0].ShouldNotContain("uploads:/app/uploads"); // not on pg
    }

    [Fact]
    public async Task AServiceFile_DeclaresTheVolumesItsServiceUses()
    {
        var cfg = Cfg();
        cfg.Volumes = new() { ["uploads"] = "local" };
        cfg.BindMounts = new() { ["api"] = ["uploads:/app/uploads"] };
        var generator = new ComposeFileGenerator();
        var services = await generator.GenerateAsync(Manifest(), Fixtures.ComposeConfig(), cfg, Ct);

        var api = await File.ReadAllTextAsync(await generator.WriteServiceFileAsync(services.Single(s => s.Name == "api"), _dir.Path, cfg, Ct), Ct);
        var pg = await File.ReadAllTextAsync(await generator.WriteServiceFileAsync(services.Single(s => s.Name == "pg"), _dir.Path, cfg, Ct), Ct);

        api.ShouldContain("volumes:\n  uploads:\n    driver: local");
        api.ShouldNotContain("pg-data");
        pg.ShouldContain("  shop.apphost-3f2a1b-pg-data:\n");
        pg.ShouldNotContain("  uploads:");
    }

    [Theory]
    [InlineData("shop.apphost-3f2a1b-pg-data", "shop.apphost-3f2a1b-pg-data")]
    [InlineData("my volume/with:odd chars", "my-volume-with-odd-chars")]
    [InlineData("-leading", "leading")]
    public void VolumeNames_BecomeKeysComposeAccepts(string name, string key)
        => ComposeVolumes.Key(name).ShouldBe(key);

    // ── Plan won't leave data behind ──────────────────────────────────────────

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };

    /// <summary>
    /// pg runs (container c1), with <paramref name="mountAtDataPath"/> at /var/lib/postgresql/data, and
    /// Docker has <paramref name="volumeExists"/> for testproject_shop.apphost-3f2a1b-pg-data.
    /// </summary>
    private static FakeProcessRunner Docker(string? mountAtDataPath, bool volumeExists) => new FakeProcessRunner()
        .When(["ps", "--services"], new ProcessResult(0, "pg\napi\n", ""))
        .When(["--dry-run"], new ProcessResult(0, "", ""))
        .When(["volume", "inspect"], volumeExists
            ? new ProcessResult(0, "[{}]", "")
            : new ProcessResult(1, "", "Error response from daemon: get x: no such volume"))
        .When(s => s.Args is ["ps", "-a", "-q", ..] && s.Args.Contains("label=com.docker.compose.service=pg"),
            _ => new ProcessResult(0, "c1aaaaaaaaaaaaaaaa\n", ""))
        .When(s => s.Args is ["inspect", "c1aaaaaaaaaaaaaaaa"], _ => new ProcessResult(0,
            mountAtDataPath is null
                ? """[{"Id":"c1aaaaaaaaaaaaaaaa","Image":"sha256:1","State":{"Status":"running"},"Mounts":[]}]"""
                : $$"""[{"Id":"c1aaaaaaaaaaaaaaaa","Image":"sha256:1","State":{"Status":"running"},"Mounts":[{"Type":"volume","Name":"{{mountAtDataPath}}","Destination":"/var/lib/postgresql/data"}]}]""",
            ""));

    [Fact]
    public async Task Plan_Stops_WhenTheDataIsInAnotherVolume_AndTheNewOneDoesntExist()
    {
        var fake = Docker(mountAtDataPath: "3a7f0c0ffee", volumeExists: false);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).PlanAsync(Manifest(), Fixtures.ComposeConfig(), _dir.Path, Ct));

        ex.Message.ShouldContain("pg keeps its data at /var/lib/postgresql/data in volume 3a7f0c0ffee");
        ex.Message.ShouldContain("docker volume create --label com.docker.compose.project=testproject " +
                                 "--label com.docker.compose.volume=shop.apphost-3f2a1b-pg-data testproject_shop.apphost-3f2a1b-pg-data");
        ex.Message.ShouldContain("--volumes-from c1aaaaaaaaaa:ro");
    }

    [Fact]
    public async Task Plan_GoesOn_OnceTheVolumeExists()
    {
        var plan = await Target(Docker(mountAtDataPath: "3a7f0c0ffee", volumeExists: true))
            .PlanAsync(Manifest(), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ShouldNotBeNull();
    }

    /// <summary>Nothing at the path yet (a first deploy, or an image without a data volume): Compose creates the volume.</summary>
    [Fact]
    public async Task Plan_GoesOn_WhenNothingIsAtThePathYet()
    {
        var plan = await Target(Docker(mountAtDataPath: null, volumeExists: false))
            .PlanAsync(Manifest(), Fixtures.ComposeConfig(), _dir.Path, Ct);

        plan.ShouldNotBeNull();
    }

    // ── Destroy ───────────────────────────────────────────────────────────────

    /// <summary>Before, destroy --volumes also removed every name in compose.volumes, host-wide.</summary>
    [Fact]
    public async Task DestroyWithVolumes_RemovesOnlyTheProjectsVolumes_NotVolumesThatShareAName()
    {
        var fake = new FakeProcessRunner().When(["volume", "ls"], new ProcessResult(0, "testproject_uploads\n", ""));
        var config = Fixtures.ComposeConfig();
        config.TargetConfig["compose"] = JsonSerializer.SerializeToElement(new { projectName = "testproject", volumes = new { uploads = "local" } });

        var removed = await Target(fake).DestroyEnvironmentAsync(config, new DeleteOptions { RemoveVolumes = true }, Ct);

        removed.ShouldContain("volume testproject_uploads");
        fake.Calls.Where(c => c.Args is ["volume", "rm", ..]).Select(c => c.Args[^1]).ShouldBe(["testproject_uploads"]);
    }

    [Fact]
    public async Task Apply_NoLongerCreatesUnprefixedVolumes()
    {
        var fake = new FakeProcessRunner();
        var config = Fixtures.ComposeConfig();
        config.TargetConfig["compose"] = JsonSerializer.SerializeToElement(new { projectName = "testproject", volumes = new { uploads = "local" } });
        await File.WriteAllTextAsync(Path.Combine(_dir.Path, "compose.yml"), "services: {}\n", Ct);

        await Target(fake).ApplyAsync(Fixtures.SingleService("api"), config, _dir.Path, Ct);

        fake.Calls.Any(c => c.Args is ["volume", "create", ..]).ShouldBeFalse();
    }
}
