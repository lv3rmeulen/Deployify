using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;

namespace Deployify.Target.Radius.Tests;

internal static class RadiusFixtures
{
    /// <summary>A public API that talks to a Redis container.</summary>
    public static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0",
                Path = "Api/Api.csproj",
                Env = new Dictionary<string, string>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["ConnectionStrings__cache"] = "{cache.bindings.tcp.host}:{cache.bindings.tcp.port}"
                },
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { Scheme = "http", Protocol = "tcp", ContainerPort = 8080, IsExternal = true }
                }
            },
            ["cache"] = new()
            {
                Type = "container.v0",
                Image = "docker.io/library/redis:7",
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["tcp"] = new() { Scheme = "tcp", Protocol = "tcp", ContainerPort = 6379 }
                }
            }
        }
    };

    public static EnvironmentConfig Config(string radiusSettings = """{ "Group": "shop-prod", "Environment": "prod" }""")
    {
        var settings = JsonDocument.Parse(radiusSettings).RootElement.Clone();
        return new EnvironmentConfig
        {
            Name = "prod",
            ContainerRegistry = "registry.example.com/shop",
            ImageTag = "1.0"
        }.WithTargetConfig(RadiusTargetConfig.Key, settings);
    }
}

/// <summary>Answers every rad call from a function and remembers what was asked.</summary>
internal sealed class FakeRad(Func<ProcessSpec, ProcessResult> handler) : IProcessRunner
{
    public List<ProcessSpec> Calls { get; } = [];

    public Task<ProcessResult> RunAsync(ProcessSpec spec, CancellationToken ct = default)
    {
        Calls.Add(spec);
        return Task.FromResult(handler(spec));
    }

    public static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    public static ProcessResult Fail(string stderr, int exitCode = 1) => new(exitCode, "", stderr);
}
