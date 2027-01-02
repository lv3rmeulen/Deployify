using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

using Deployify.Core.Jobs;

namespace Deployify.Core.Tests;

public sealed class HttpProbesTests
{
    private static HttpProbe Probe(string path, bool https = false) => new("readiness", 8080, path, https, new ResourceProbe("readiness", "http", path));

    [Fact]
    public void ShellCommand_EncodesWhatAShellWouldRead()
    {
        var command = HttpProbes.ShellCommand(Probe("/a'b\"c$(id)`d`;e?x=1&y=2"));

        command.ShouldContain("/a%27b%22c%24%28id%29%60d%60%3Be?x=1&y=2");
        command.ShouldNotContain("$(id)");
    }

    [Fact]
    public void ShellCommand_OverHttps_LeavesOutBash_WhichHasNoTls()
    {
        var command = HttpProbes.ShellCommand(Probe("/health", https: true));

        command.ShouldContain("https://127.0.0.1:8080/health");
        command.ShouldNotContain("bash");
    }

    /// <summary>As the manifest travels to a plugin target, and into the state store.</summary>
    [Fact]
    public void Probes_SurviveTheManifestsJson()
    {
        var manifest = new AspireManifest { Resources = new() { ["api"] = new AspireResource { Type = "project.v0" } } }.WithProbes("api", Probes.Readiness());

        var copy = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(manifest))!;

        ResourceProbe.Read(copy.Resources["api"]).ShouldBe([Probes.Readiness()]);
    }

    [Fact]
    public void AJob_HasNoProbes_AndNoReplicas()
    {
        var manifest = new AspireManifest { Resources = new() { ["migrate"] = new AspireResource { Type = "project.v0", Annotations = new() { [JobAnnotations.Job] = "true" } } } };
        manifest.WithProbes("migrate", Probes.Readiness());
        manifest.WithReplicas("migrate", 3);

        ResourceProbe.Read(manifest.ForJob("migrate").Resources["migrate"]).ShouldBeEmpty();
        ResourceReplicas.Read(manifest.ForJob("migrate").Resources["migrate"]).ShouldBeNull();
        ResourceProbe.Read(manifest.Resources["migrate"]).ShouldNotBeEmpty();
    }
}
