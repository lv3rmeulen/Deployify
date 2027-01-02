using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>A container's arguments and entrypoint from the AppHost reach Compose (#23).</summary>
public sealed class ComposeArgsTests : IDisposable
{
    private readonly TempDir _dir = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    /// <summary>Redis with arguments (one with a secret parameter, one with a dollar) and an entrypoint.</summary>
    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>("""
        {
          "resources": {
            "cache-password": {
              "type": "parameter.v0",
              "value": "{cache-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "cache": {
              "type": "container.v0",
              "image": "docker.io/library/redis:7.4",
              "entrypoint": "redis-server",
              "args": [ "--save", "60", "1", "--requirepass", "{cache-password.value}", "--name", "cost$5" ]
            }
          }
        }
        """)!;

    private async Task<(string Merged, string Service)> WriteAsync(bool envFile)
    {
        var config = Fixtures.ComposeConfig();
        config.Parameters["cache-password"] = "S3cret";
        var cfg = new ComposeTargetConfig { ProjectName = "testproject", GenerateEnvFile = envFile, GenerateProfiles = false };
        var generator = new ComposeFileGenerator();
        var services = await generator.GenerateAsync(Manifest(), config, cfg, Ct);
        var service = await File.ReadAllTextAsync(await generator.WriteServiceFileAsync(services[0], _dir.Path, cfg, Ct), Ct);
        var merged = await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct), Ct);
        return (merged, service);
    }

    [Fact]
    public async Task Args_AreTheCommand_AndTheEntrypointIsKept()
    {
        var (merged, service) = await WriteAsync(envFile: true);

        foreach (var yaml in new[] { merged, service })
        {
            yaml.ShouldContain("entrypoint:\n      - redis-server\n");
            yaml.ShouldContain("command:\n      - --save\n      - \"60\"\n      - \"1\"\n      - --requirepass\n");
            yaml.ShouldContain("- cost$$5"); // Compose would read $5 as a variable
        }
    }

    /// <summary>A secret argument is a reference, filled from a .env file, never the value itself.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecretArgument_IsAReference_FilledFromEnvFiles(bool envFile)
    {
        var (merged, service) = await WriteAsync(envFile);

        merged.ShouldContain("- ${Parameters__cache_password}");
        merged.ShouldNotContain("S3cret");
        service.ShouldNotContain("S3cret");
        (await File.ReadAllTextAsync(Path.Combine(_dir.Path, ".env"), Ct)).ShouldContain("Parameters__cache_password='S3cret'");
        (await File.ReadAllTextAsync(Path.Combine(_dir.Path, "cache", ".env"), Ct)).ShouldContain("Parameters__cache_password='S3cret'");
    }

    [Fact]
    public async Task WithoutArgs_ThereIsNoCommand()
    {
        var generator = new ComposeFileGenerator();
        var cfg = new ComposeTargetConfig { ProjectName = "testproject", GenerateProfiles = false };
        var services = await generator.GenerateAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), cfg, Ct);

        var yaml = await File.ReadAllTextAsync(await generator.WriteMergedFileAsync(services, _dir.Path, cfg, Ct), Ct);

        yaml.ShouldNotContain("command:");
        yaml.ShouldNotContain("entrypoint:");
    }
}
