using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>
/// The .env files that hold secrets: owner-only from the moment they exist, and removed once nothing
/// needs them (#19).
/// </summary>
public sealed class ComposeSecretFileTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    [Fact]
    public async Task ANewSecretFile_IsOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_dir.Path, ".env");

        await ComposeFileGenerator.WriteSecretFileAsync(path, "A='1'\n", Ct);

        File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
        (await File.ReadAllTextAsync(path, Ct)).ShouldBe("A='1'\n");
    }

    /// <summary>An existing file that others could read is restricted before the new secrets go in.</summary>
    [Fact]
    public async Task AnExistingSecretFile_IsRestrictedBeforeItIsWritten()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_dir.Path, ".env");
        await File.WriteAllTextAsync(path, "OLD='a much longer old value'\n", Ct);
        File.SetUnixFileMode(path, OwnerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        await ComposeFileGenerator.WriteSecretFileAsync(path, "NEW='1'\n", Ct);

        File.GetUnixFileMode(path).ShouldBe(OwnerOnly);
        (await File.ReadAllTextAsync(path, Ct)).ShouldBe("NEW='1'\n");
    }

    private static AspireManifest Manifest(params string[] services)
    {
        var manifest = new AspireManifest();
        foreach (var name in services)
        {
            manifest.Resources[name] = new AspireResource
            {
                Type = "container.v0", Image = "docker.io/library/redis:7",
                Env = new() { ["PASSWORD"] = "{pw.value}" }
            };
        }

        manifest.Resources["pw"] = System.Text.Json.JsonSerializer.Deserialize<AspireResource>(
            """{ "type": "parameter.v0", "value": "{pw.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } }""")!;
        return manifest;
    }

    private async Task WriteAllAsync(AspireManifest manifest, ComposeTargetConfig cfg)
    {
        var config = Fixtures.ComposeConfig();
        config.Parameters["pw"] = "S3cret";
        var generator = new ComposeFileGenerator();
        var services = await generator.GenerateAsync(manifest, config, cfg, Ct);
        foreach (var svc in services)
        {
            await generator.WriteServiceFileAsync(svc, _dir.Path, cfg, Ct);
        }

        await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct);
    }

    [Fact]
    public async Task TheFilesOfARemovedService_AreDeleted_WithItsSecrets()
    {
        var cfg = new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = true, GenerateProfiles = false };
        await WriteAllAsync(Manifest("cache", "old"), cfg);
        File.Exists(Path.Combine(_dir.Path, "old", ".env")).ShouldBeTrue();

        await WriteAllAsync(Manifest("cache"), cfg);

        Directory.Exists(Path.Combine(_dir.Path, "old")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir.Path, "cache", ".env")).ShouldBeTrue();
    }

    [Fact]
    public async Task FoldersDeployifyDidntWrite_AreLeftAlone()
    {
        var cfg = new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = true, GenerateProfiles = false };
        var mine = Path.Combine(_dir.Path, "config");
        Directory.CreateDirectory(mine);
        await File.WriteAllTextAsync(Path.Combine(mine, "compose.yml"), "services: {}\n", Ct);
        await File.WriteAllTextAsync(Path.Combine(mine, ".env"), "KEEP=1\n", Ct);
        Directory.CreateDirectory(Path.Combine(_dir.Path, ".deployify-rollback"));

        await WriteAllAsync(Manifest("cache"), cfg);

        File.Exists(Path.Combine(mine, "compose.yml")).ShouldBeTrue();
        File.Exists(Path.Combine(mine, ".env")).ShouldBeTrue();
        Directory.Exists(Path.Combine(_dir.Path, ".deployify-rollback")).ShouldBeTrue();
    }

    /// <summary>After switching from inline env to env files, the top-level .env with the secrets goes.</summary>
    [Fact]
    public async Task TheTopLevelEnvFile_IsDeleted_WhenNothingNeedsItAnyMore()
    {
        await WriteAllAsync(Manifest("cache"), new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = false, GenerateProfiles = false });
        File.Exists(Path.Combine(_dir.Path, ".env")).ShouldBeTrue();

        await WriteAllAsync(Manifest("cache"), new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = true, GenerateProfiles = false });

        File.Exists(Path.Combine(_dir.Path, ".env")).ShouldBeFalse();
        File.Exists(Path.Combine(_dir.Path, "cache", ".env")).ShouldBeTrue();
    }
}
