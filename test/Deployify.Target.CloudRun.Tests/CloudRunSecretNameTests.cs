using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>Two env vars that would share a Secret Manager secret stop plan, rather than overwrite each other's value.</summary>
public sealed class CloudRunSecretNameTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><c>a-b</c> reads <c>C</c>, and <c>a</c> reads <c>b-C</c>: both <c>deployify-prod-a-b-C</c>.</summary>
    private static AspireManifest Manifest()
    {
        var manifest = Fixtures.Manifest();
        foreach (var (name, key) in new[] { ("a-b", "C"), ("a", "b-C") })
        {
            manifest.Resources[name] = new AspireResource
            {
                Type = "container.v0", Image = "docker.io/library/nginx:1",
                Env = new Dictionary<string, string> { [key] = "{api-key.value}" },
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 80 }
                }
            };
        }

        return manifest;
    }

    [Fact]
    public void Collisions_NameBothEnvVars()
    {
        var services = new[]
        {
            new CloudRunService { Name = "a-b", SecretEnv = new() { ["C"] = default! } },
            new CloudRunService { Name = "a", SecretEnv = new() { ["b-C"] = default!, ["OTHER"] = default! } }
        };

        var collision = CloudRunManifestGenerator.SecretCollisionsBy(services, "deployify-prod").ShouldHaveSingleItem();

        collision.Services.ShouldBe(["a-b", "a"], ignoreOrder: true);
        collision.Message.ShouldContain("C of a-b and b-C of a");
        collision.Message.ShouldContain("deployify-prod-a-b-C");
    }

    [Fact]
    public void DifferentNames_DontCollide()
        => CloudRunManifestGenerator.SecretCollisions(
            [new CloudRunService { Name = "api", SecretEnv = new() { ["KEY"] = default! } },
             new CloudRunService { Name = "web", SecretEnv = new() { ["KEY"] = default! } }], "deployify-prod").ShouldBeEmpty();

    [Fact]
    public async Task Plan_Stops_BeforeWritingAnything()
    {
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Fixtures.Target(new FakeProcessRunner()).GenerateAsync(Manifest(), Fixtures.Config(), dir, Ct));

        ex.Message.ShouldContain("deployify-prod-a-b-C");
        Directory.GetFiles(dir).ShouldBeEmpty();
    }

    [Fact]
    public async Task Validate_ReportsItOnBothServices()
    {
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;

        var results = await Fixtures.Target(new FakeProcessRunner()).ValidateAsync(Manifest(), Fixtures.Config(), dir, Ct);

        results.Where(r => r.Errors.Any(e => e.Contains("would share the Secret Manager secret")))
            .Select(r => Path.GetFileName(r.ArtifactName)).ShouldBe(["a-b.service.json", "a.service.json"], ignoreOrder: true);
    }
}
