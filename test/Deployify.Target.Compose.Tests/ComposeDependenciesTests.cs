using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary><c>depends_on</c> follows <c>WaitFor</c> too (#55), and never goes in a circle, which Compose refuses (#73).</summary>
public sealed class ComposeDependenciesTests
{
    private static AspireResource Service(string[]? uses = null, string? waitsFor = null) => new()
    {
        Type = "container.v1",
        Image = "example/app:1",
        References = uses?.Select(u => new AspireReference { Name = u }).ToList(),
        Annotations = waitsFor is null ? null : new() { [JobAnnotations.WaitsFor] = waitsFor }
    };

    private static async Task<Dictionary<string, ComposeService>> GenerateAsync(
        Dictionary<string, AspireResource> resources, WarningLoggers? loggers = null)
        => (await new ComposeFileGenerator(loggers?.CreateLogger("compose")).GenerateAsync(
                new AspireManifest { Resources = resources }, Fixtures.ComposeConfig(), new ComposeTargetConfig(), TestContext.Current.CancellationToken))
            .ToDictionary(s => s.Name);

    [Fact]
    public async Task AWait_WithoutAReference_IsADependency()
        => (await GenerateAsync(new() { ["web"] = Service(waitsFor: "api"), ["api"] = Service() }))["web"].DependsOn.ShouldBe(["api"]);

    [Fact]
    public async Task AWaitForADatabase_IsAWaitForItsServer()
    {
        var services = await GenerateAsync(new()
        {
            ["pg"] = Service(),
            ["db"] = new() { Type = "value.v0", Parent = "pg" },
            ["api"] = Service(waitsFor: "db")
        });

        services["api"].DependsOn.ShouldBe(["pg"]);
    }

    [Fact]
    public async Task AWaitForAJobOrAValue_IsNoDependency()
    {
        var job = Service();
        job.Annotations = new() { [JobAnnotations.Job] = "true" };

        var services = await GenerateAsync(new()
        {
            ["migrate"] = job, ["setting"] = new() { Type = "parameter.v0" }, ["api"] = Service(waitsFor: "migrate,setting")
        });

        services["api"].DependsOn.ShouldBeEmpty();
    }

    [Fact]
    public async Task ServicesThatReferToEachOther_StartOneAfterTheOther()
    {
        using var loggers = new WarningLoggers();
        var services = await GenerateAsync(new() { ["api"] = Service(["web"]), ["web"] = Service(["api"]) }, loggers);

        services["api"].DependsOn.ShouldBe(["web"]);
        services["web"].DependsOn.ShouldBeEmpty();
        services["web"].Uses.ShouldBe(["api"], customMessage: "explain and graph still show it");
        loggers.Warnings.ShouldBeEmpty("a reference needs only the name");
    }

    [Fact]
    public async Task AWait_WinsOverAReference()
    {
        var services = await GenerateAsync(new() { ["api"] = Service(["web"]), ["web"] = Service(waitsFor: "api") });

        services["web"].DependsOn.ShouldBe(["api"]);
        services["api"].DependsOn.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALongerCircle_IsOpenedToo()
    {
        var services = await GenerateAsync(new() { ["a"] = Service(["b"]), ["b"] = Service(["c"]), ["c"] = Service(["a"]) });

        services["a"].DependsOn.ShouldBe(["b"]);
        services["b"].DependsOn.ShouldBe(["c"]);
        services["c"].DependsOn.ShouldBeEmpty();
    }

    [Fact]
    public async Task WaitsInACircle_GiveAWarning()
    {
        using var loggers = new WarningLoggers();
        await GenerateAsync(new() { ["a"] = Service(waitsFor: "b"), ["b"] = Service(waitsFor: "a") }, loggers);

        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("b doesn't wait for a to start");
    }
}
