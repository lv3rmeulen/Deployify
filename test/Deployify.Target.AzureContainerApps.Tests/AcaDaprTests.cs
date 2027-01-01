using System;
using System.Collections.Generic;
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

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// Dapr settings belong under <c>properties.configuration.dapr</c>. They used to be written directly
/// under <c>properties</c>, where Container Apps doesn't read them, so no sidecar started.
/// </summary>
public sealed class AcaDaprTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireManifest Manifest(bool dapr = true, bool binding = true)
    {
        var manifest = AcaFixtures.SingleService("orders");
        var orders = manifest.Resources["orders"];
        if (dapr)
        {
            orders.Annotations = new Dictionary<string, string> { ["dapr/enabled"] = "true", ["dapr/app-id"] = "orders-id" };
        }

        if (!binding)
        {
            orders.Bindings = null;
        }

        return manifest;
    }

    private static async Task<JsonElement> PropertiesAsync(AspireManifest manifest)
    {
        var config = AcaFixtures.AcaConfig();
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(manifest, config, new AcaTargetConfig(), Ct)).Single();
        return JsonDocument.Parse(generator.SpecJson(app, config, new AcaTargetConfig())).RootElement.GetProperty("properties");
    }

    [Fact]
    public async Task Dapr_IsInTheConfiguration()
    {
        var properties = await PropertiesAsync(Manifest());

        properties.TryGetProperty("dapr", out _).ShouldBeFalse();
        var dapr = properties.GetProperty("configuration").GetProperty("dapr");
        dapr.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        dapr.GetProperty("appId").GetString().ShouldBe("orders-id");
        dapr.GetProperty("appPort").GetInt32().ShouldBe(8080);
    }

    [Fact]
    public async Task AWorkerWithDapr_HasNoAppPort()
    {
        var dapr = (await PropertiesAsync(Manifest(binding: false))).GetProperty("configuration").GetProperty("dapr");

        dapr.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        dapr.TryGetProperty("appPort", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task WithoutDapr_ThereAreNoDaprSettings()
        => (await PropertiesAsync(Manifest(dapr: false))).GetProperty("configuration").TryGetProperty("dapr", out _).ShouldBeFalse();

    [Fact]
    public async Task ARunOnceJob_HasNoDapr()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = AcaFixtures.AcaConfig();
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(Manifest(), config, new AcaTargetConfig(), Ct)).Single();

        var path = await generator.WriteJobSpecAsync(app, config, new AcaTargetConfig(), dir.Path, TimeSpan.FromMinutes(5), Ct);

        (await File.ReadAllTextAsync(path, Ct)).ShouldNotContain("\"dapr\"");
    }

    // ── port and protocol ────────────────────────────────────────────────────

    private static AspireBinding Http(int port, string transport = "http") => new() { Scheme = "http", Protocol = "tcp", Transport = transport, TargetPort = port };

    private static AspireManifest WithEndpoints(string? protocol, int? appPort, params (string Name, AspireBinding Binding)[] endpoints)
    {
        var manifest = Manifest();
        var orders = manifest.Resources["orders"];
        orders.Bindings = endpoints.ToDictionary(e => e.Name, e => e.Binding);
        if (protocol is not null)
        {
            orders.Annotations!["dapr/app-protocol"] = protocol;
        }

        if (appPort is not null)
        {
            orders.Annotations!["dapr/app-port"] = appPort.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return manifest;
    }

    private static async Task<(int Port, string? Protocol)> SidecarCallsAsync(AspireManifest manifest)
    {
        var dapr = (await PropertiesAsync(manifest)).GetProperty("configuration").GetProperty("dapr");
        return (dapr.GetProperty("appPort").GetInt32(), dapr.TryGetProperty("appProtocol", out var p) ? p.GetString() : null);
    }

    [Fact]
    public async Task AGrpcApp_GetsGrpc_FromItsHttp2Endpoint()
        => (await SidecarCallsAsync(WithEndpoints(null, null, ("http", Http(8080, "http2"))))).ShouldBe((8080, "grpc"));

    [Theory]
    [InlineData(null, 8080, "http")]   // the first endpoint, as before
    [InlineData("http", 8080, "http")] // written out, or an update would keep an earlier grpc
    [InlineData("grpc", 5000, "grpc")]
    [InlineData("GRPC", 5000, "grpc")]
    public async Task WithBothKinds_TheAppProtocolPicksTheEndpoint(string? protocol, int port, string? written)
        => (await SidecarCallsAsync(WithEndpoints(protocol, null, ("http", Http(8080)), ("grpc", Http(5000, "http2"))))).ShouldBe((port, written));

    [Fact]
    public async Task TheAppPort_PicksTheEndpoint()
    {
        (await SidecarCallsAsync(WithEndpoints(null, 5000, ("http", Http(8080)), ("grpc", Http(5000, "http2"))))).ShouldBe((5000, "grpc"));
        // gRPC on a plain TCP endpoint.
        (await SidecarCallsAsync(WithEndpoints("grpc", 7000, ("http", Http(8080)),
            ("rpc", new AspireBinding { Scheme = "tcp", Protocol = "tcp", Transport = "tcp", TargetPort = 7000 })))).ShouldBe((7000, "grpc"));
    }

    [Fact]
    public async Task AnAppPortNoEndpointListensOn_IsNotUsed()
        => (await SidecarCallsAsync(WithEndpoints(null, 5123, ("http", Http(8080))))).ShouldBe((8080, "http"));

    [Fact]
    public async Task AnExplicitHttp_WinsOverAnHttp2Endpoint()
        => (await SidecarCallsAsync(WithEndpoints("http", null, ("http", Http(8080, "http2"))))).ShouldBe((8080, "http"));

    [Theory]
    [InlineData("grpcs")]
    [InlineData("https")]
    [InlineData("h2c")]
    public async Task AProtocolContainerAppsDoesntHave_StopsPlan(string protocol)
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = new FakeProcessRunner().When(["containerapp", "list"], new ProcessResult(0, "[]", ""));
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };
        var manifest = WithEndpoints(protocol, null, ("http", Http(8080)));

        (await Should.ThrowAsync<InvalidOperationException>(() => target.PlanAsync(manifest, AcaFixtures.AcaConfig(), dir.Path, Ct)))
            .Message.ShouldContain($"'{protocol}'");
        (await target.ValidateAsync(manifest, AcaFixtures.AcaConfig(), dir.Path, Ct)).Single().Errors.ShouldContain(e => e.Contains($"'{protocol}'"));
    }

    // ── turning Dapr off ─────────────────────────────────────────────────────

    /// <summary>Applies the manifest over an app named <c>orders</c>, and returns the spec az was given, and as which command.</summary>
    private static async Task<(string Command, JsonElement Configuration)> ApplyOverAsync(AspireManifest manifest, string? liveDapr)
    {
        using var dir = new AcaFixtures.TempDir();
        var live = liveDapr is null ? "[]" : $$"""
            [ { "name": "orders", "id": "/x", "tags": { "deployify-managed-by": "deployify" },
                "properties": { "configuration": { "dapr": {{liveDapr}} } } } ]
            """;
        (string, JsonElement) deployed = default;
        var specPath = "";
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, live, ""))
            .When(s => s.Args[0] == "containerapp" && s.Args[1] is "create" or "update", s =>
            {
                specPath = s.Args[s.Args.ToList().IndexOf("--yaml") + 1];
                deployed = (s.Args[1], JsonDocument.Parse(File.ReadAllText(specPath)).RootElement.GetProperty("properties").GetProperty("configuration").Clone());
                return new ProcessResult(0, """{"id":"/x"}""", "");
            });
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };
        var config = AcaFixtures.AcaConfig();
        await target.PlanAsync(manifest, config, dir.Path, Ct);

        (await target.ApplyAsync(manifest, config, dir.Path, Ct)).ShouldAllBe(r => r.Success);

        // A changed copy is a temp file, which is cleaned up; the planned spec stays as it is.
        File.Exists(specPath).ShouldBe(specPath.StartsWith(dir.Path, StringComparison.Ordinal));
        File.ReadAllText(Path.Combine(dir.Path, "orders.containerapp.json")).ShouldNotContain("\"enabled\": false");
        return deployed;
    }

    [Fact]
    public async Task AnAppThatHadDapr_GetsItTurnedOff()
    {
        // az containerapp update keeps what the spec leaves out.
        var (command, configuration) = await ApplyOverAsync(Manifest(dapr: false), """{ "enabled": true, "appId": "orders-id" }""");

        command.ShouldBe("update");
        configuration.GetProperty("dapr").GetProperty("enabled").GetBoolean().ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("""{ "enabled": false }""")]
    public async Task AnAppWithoutDapr_IsDeployedAsPlanned(string? live)
        => (await ApplyOverAsync(Manifest(dapr: false), live)).Configuration.TryGetProperty("dapr", out _).ShouldBeFalse();

    [Fact]
    public async Task AnAppThatKeepsDapr_KeepsIt()
        => (await ApplyOverAsync(Manifest(), """{ "enabled": true }""")).Configuration
            .GetProperty("dapr").GetProperty("enabled").GetBoolean().ShouldBeTrue();

    [Fact]
    public async Task ACandidate_LeavesDaprOn_ForTheRunningRevision()
    {
        using var dir = new AcaFixtures.TempDir();
        var specPath = Path.Combine(dir.Path, "orders.containerapp.json");
        await File.WriteAllTextAsync(specPath, """{ "properties": { "configuration": {} } }""", Ct);
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, """[ { "name": "orders", "properties": { "configuration": { "dapr": { "enabled": true } } } } ]""", ""))
            .When(["containerapp", "update"], new ProcessResult(0, """{"id":"/x"}""", ""));

        await new AcaCliClient(new AcaTargetConfig(), NullLogger.Instance, fake).DeployAppAsync(specPath, "orders", "hash", Ct, keepDapr: true);

        fake.Single("containerapp", "update").Args.ShouldContain(specPath);
    }
}
