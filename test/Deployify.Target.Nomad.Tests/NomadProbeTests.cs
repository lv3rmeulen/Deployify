using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>The AppHost's <c>WithHttpProbe</c> as Nomad service checks.</summary>
public sealed class NomadProbeTests
{
    private const long Second = 1_000_000_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireBinding Http(int port, string scheme = "http")
        => new() { Scheme = scheme, Protocol = "tcp", Transport = "http", TargetPort = port };

    private static async Task<List<JsonNode>> ChecksAsync(
        ResourceProbe[] probes, object? settings = null, Dictionary<string, AspireBinding>? bindings = null, string type = "project.v0")
    {
        var manifest = Fixtures.SingleService("api", type);
        manifest.Resources["api"].Bindings = bindings ?? new() { ["http"] = Http(8080) };
        manifest.Resources["api"].Annotations = new()
        {
            [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = JsonSerializer.Serialize(probes, ResourceProbe.JsonOptions)
        };
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(), "nomad", settings ?? new { });
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        using var dir = new TempDir();
        var jobs = await generator.GenerateAsync(manifest, config, Ct);
        var job = await NomadJobJson.ReadAsync(await generator.WriteJobAsync(jobs[0], config, dir.Path, Ct));
        return [.. (job.Group["Services"]![0]!["Checks"] as JsonArray ?? []).Select(c => c!)];
    }

    private static ResourceProbe Readiness(string endpoint = "http") => new("readiness", endpoint, "/health") { PeriodSeconds = 5, TimeoutSeconds = 1, FailureThreshold = 4, SuccessThreshold = 2 };

    private static ResourceProbe Liveness(string endpoint = "http") => new("liveness", endpoint, "alive") { PeriodSeconds = 20, FailureThreshold = 5 };

    [Fact]
    public async Task ReadinessNeverRestarts_LivenessDoes_AndTogetherTheyReplaceTheEnvironmentsCheck()
    {
        var checks = await ChecksAsync([Readiness(), Liveness()]);

        checks.Count.ShouldBe(2);
        ((string?)checks[0]["Path"]).ShouldBe("/health");
        ((long)checks[0]["Interval"]!).ShouldBe(5 * Second);
        ((long)checks[0]["Timeout"]!).ShouldBe(Second);
        checks[0]["CheckRestart"].ShouldBeNull();
        checks[0]["PortLabel"].ShouldBeNull("the service's own port");
        ((string?)checks[1]["Path"]).ShouldBe("/alive");
        ((long)checks[1]["Timeout"]!).ShouldBe(2 * Second, "healthCheckTimeout");
        ((int)checks[1]["CheckRestart"]!["Limit"]!).ShouldBe(5);
        ((long)checks[1]["CheckRestart"]!["Grace"]!).ShouldBe(600 * Second, "healthyDeadline");
    }

    [Fact]
    public async Task OnlyReadiness_LeavesTheRestartsToTheEnvironmentsCheck()
    {
        var checks = await ChecksAsync([Readiness()]);

        checks.Select(c => (string?)c["Type"]).ShouldBe(["tcp", "http"]);
        checks[0]["CheckRestart"].ShouldNotBeNull();
        checks[1]["CheckRestart"].ShouldBeNull();
    }

    [Fact]
    public async Task OnlyLiveness_TakesTheRestartsFromTheEnvironmentsCheck()
    {
        var checks = await ChecksAsync([Liveness()], new { healthCheckType = "http", healthCheckPath = "/ready" });

        ((string?)checks[0]["Path"]).ShouldBe("/ready");
        checks[0]["CheckRestart"].ShouldBeNull();
        checks[1]["CheckRestart"].ShouldNotBeNull();
    }

    [Theory]
    [InlineData(60, 310)] // 10 + 5 × 60: longer than the grace that is set
    [InlineData(3, 60)]
    public async Task Startup_IsTheLeastTimeBeforeARestart(int failures, int grace)
    {
        var startup = new ResourceProbe("startup", "http", "/started") { InitialDelaySeconds = 10, PeriodSeconds = 5, FailureThreshold = failures };

        var check = (await ChecksAsync([startup], new { healthCheckGrace = "1m" })).ShouldHaveSingleItem();

        ((string?)check["Type"]).ShouldBe("tcp", "Nomad has no startup probe");
        ((long)check["CheckRestart"]!["Grace"]!).ShouldBe(grace * Second);
    }

    [Theory]
    [InlineData("nomad", null, null)] // it turns a job with either down
    [InlineData("consul", 2, 4)]
    public async Task OnlyConsul_CountsResults(string provider, int? success, int? failures)
    {
        var checks = await ChecksAsync([Readiness(), Liveness()], new { serviceProvider = provider });

        ((int?)checks[0]["SuccessBeforePassing"]).ShouldBe(success);
        ((int?)checks[0]["FailuresBeforeCritical"]).ShouldBe(failures);
        checks[1]["FailuresBeforeCritical"].ShouldBeNull("its CheckRestart counts them");
    }

    [Theory]
    [InlineData("project.v0", null, null)]
    [InlineData("container.v0", "https", "https")]
    public async Task AProbeOnHttps_CallsWhatTheContainerServes(string type, string? port, string? protocol)
    {
        var check = (await ChecksAsync([Readiness("https"), Liveness("https")],
            bindings: new() { ["http"] = Http(8080), ["https"] = Http(8443, "https") }, type: type))[0];

        ((string?)check["PortLabel"]).ShouldBe(port);
        ((string?)check["Protocol"]).ShouldBe(protocol);
        ((bool?)check["TLSSkipVerify"]).ShouldBe(protocol is null ? null : true);
    }

    [Theory]
    [InlineData(9090, "admin_api")]
    [InlineData(8080, null)] // shares the reservation of the service's port
    public async Task AProbeOnAnotherEndpoint_NamesItsPort_AsTheJobReservesIt(int port, string? label)
    {
        var checks = await ChecksAsync([Readiness("admin-api"), Liveness()], new { fixedPorts = true },
            new() { ["http"] = Http(8080), ["admin-api"] = Http(port) });

        ((string?)checks[0]["PortLabel"]).ShouldBe(label);
    }

    [Theory]
    [InlineData("""{ "healthCheckType": "none" }""")]
    [InlineData("""{ "registerServices": false }""")]
    public async Task TurnedOff_NothingIsChecked(string settings)
    {
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new()
        {
            [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = JsonSerializer.Serialize(new[] { Readiness(), Liveness() }, ResourceProbe.JsonOptions)
        };
        var config = Fixtures.DefaultConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse(settings).RootElement;
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        using var dir = new TempDir();
        var path = await generator.WriteJobAsync((await generator.GenerateAsync(manifest, config, Ct))[0], config, dir.Path, Ct);

        (await System.IO.File.ReadAllTextAsync(path, Ct)).ShouldNotContain("\"Checks\"");
    }

    [Fact]
    public async Task AnUnknownEndpoint_StopsThePlan()
        => (await Should.ThrowAsync<System.InvalidOperationException>(() => ChecksAsync([Readiness("admin")]))).Message.ShouldContain("'admin'");
}
