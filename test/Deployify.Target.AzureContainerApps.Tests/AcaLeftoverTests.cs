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
/// <c>az containerapp update --yaml</c> keeps every setting the spec leaves out. An app that lost its endpoints
/// would stay reachable, from the internet too, while the deploy reports success.
/// </summary>
public sealed class AcaLeftoverTests : IDisposable
{
    private const string PublicIngress = """{ "external": true, "targetPort": 8080, "transport": "Auto" }""";

    private readonly AcaFixtures.TempDir _dir = new();
    private JsonElement _configuration;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private static AspireManifest Manifest(params (string Name, AspireBinding Binding)[] bindings)
    {
        var manifest = AcaFixtures.SingleService("api");
        manifest.Resources["api"].Bindings = bindings.ToDictionary(b => b.Name, b => b.Binding);
        return manifest;
    }

    private static (string, AspireBinding) Http(string name = "http", int port = 8080)
        => (name, new AspireBinding { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = port, IsExternal = true });

    private static EnvironmentConfig Config(AcaIngressType ingressType = AcaIngressType.External)
    {
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(new { resourceGroup = "test-rg", subscriptionId = "s", ingressType = ingressType.ToString() });
        return config;
    }

    private FakeProcessRunner Azure(string? ingress, string mode = "Single")
        => new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, $$"""
                [ { "name": "api", "id": "/x", "tags": { "deployify-managed-by": "deployify" },
                    "properties": { "configuration": { "activeRevisionsMode": "{{mode}}", "ingress": {{ingress ?? "null"}} } } } ]
                """, ""))
            .When(["containerapp", "update"], new ProcessResult(0, """{"id":"/x"}""", ""))
            .When(s => s.Args[0] == "containerapp" && s.Args[1] == "update", s =>
            {
                _configuration = JsonDocument.Parse(File.ReadAllText(s.Args[s.Args.ToList().IndexOf("--yaml") + 1])).RootElement
                    .GetProperty("properties").GetProperty("configuration").Clone();
                return new ProcessResult(0, """{"id":"/x"}""", "");
            });

    private async Task<DeploymentResult> ApplyAsync(FakeProcessRunner fake, AspireManifest manifest, EnvironmentConfig? config = null)
    {
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };
        await target.PlanAsync(manifest, config ?? Config(), _dir.Path, Ct);
        return (await target.ApplyAsync(manifest, config ?? Config(), _dir.Path, Ct)).ShouldHaveSingleItem();
    }

    private static int IndexOf(FakeProcessRunner fake, params string[] command)
        => fake.Calls.FindIndex(c => c.Args.Take(command.Length).SequenceEqual(command));

    [Theory]
    [InlineData(false)] // no endpoint anymore
    [InlineData(true)]  // ingressType None
    public async Task AnAppWithoutIngressAnymore_GetsItTurnedOff_BeforeTheUpdate(bool none)
    {
        var fake = Azure(PublicIngress);

        var result = await ApplyAsync(fake, none ? Manifest(Http()) : Manifest(), Config(none ? AcaIngressType.None : AcaIngressType.External));

        result.Success.ShouldBeTrue();
        var disable = IndexOf(fake, "containerapp", "ingress", "disable");
        disable.ShouldBeGreaterThan(-1);
        disable.ShouldBeLessThan(IndexOf(fake, "containerapp", "update"));
        fake.Calls[disable].Args.ShouldContain("api");
    }

    [Fact]
    public async Task WhenItCantBeTurnedOff_TheDeployFails()
    {
        var fake = Azure(PublicIngress).When(["ingress", "disable"], new ProcessResult(1, "", "AuthorizationFailed"));

        var result = await ApplyAsync(fake, Manifest());

        result.Success.ShouldBeFalse();
        result.Error!.ShouldContain("turn off ingress");
        IndexOf(fake, "containerapp", "update").ShouldBe(-1);
    }

    [Fact]
    public async Task AnAppThatKeepsItsIngress_OrNeverHadAny_IsLeftAlone()
    {
        var keeps = Azure(PublicIngress);
        await ApplyAsync(keeps, Manifest(Http()));
        var never = Azure(null);
        await ApplyAsync(never, Manifest());

        IndexOf(keeps, "containerapp", "ingress", "disable").ShouldBe(-1);
        IndexOf(never, "containerapp", "ingress", "disable").ShouldBe(-1);
    }

    [Fact]
    public async Task AdditionalPortsThatAreGone_AreRemoved()
    {
        var ingress = """{ "external": true, "targetPort": 8080, "additionalPortMappings": [ { "external": false, "targetPort": 9090 } ] }""";

        await ApplyAsync(Azure(ingress), Manifest(Http()));
        _configuration.GetProperty("ingress").GetProperty("additionalPortMappings").GetArrayLength().ShouldBe(0);

        await ApplyAsync(Azure(ingress), Manifest(Http(), Http("admin", 9091)));
        _configuration.GetProperty("ingress").GetProperty("additionalPortMappings").GetArrayLength().ShouldBe(1);
    }

    [Fact]
    public async Task AWorkerThatRanACanaryBefore_GoesBackToOneRevision()
    {
        await ApplyAsync(Azure(null, mode: "Multiple"), Manifest());

        _configuration.GetProperty("activeRevisionsMode").GetString().ShouldBe("Single");
    }

    [Fact]
    public async Task Diff_ShowsIngressAnEarlierDeployLeftOn()
    {
        var manifest = Manifest();
        var config = Config();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = Azure(PublicIngress) };
        await target.PlanAsync(manifest, config, _dir.Path, Ct);
        var spec = AcaFingerprint.Spec(await File.ReadAllTextAsync(Path.Combine(_dir.Path, "api.containerapp.json"), Ct));
        var app = $$"""{ "name": "api", "id": "/x", "properties": { "configuration": { "ingress": {{PublicIngress}} } } """;
        var live = AcaFingerprint.Live(JsonDocument.Parse(app + "}").RootElement);
        // As that deploy recorded it: the spec is up to date, and Azure runs what it ran then.
        var fake = new FakeProcessRunner().When(["containerapp", "list"], new ProcessResult(0,
            $$"""[ {{app}}, "tags": { "deployify-managed-by": "deployify", "deployify-spec": "{{spec}}", "deployify-live": "{{live}}" } } ]""", ""));

        var entry = (await new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake }
            .DiffAsync(manifest, config, _dir.Path, Ct)).ShouldHaveSingleItem();

        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.Field.ShouldBe("ingress");
    }

    // ── secrets ──────────────────────────────────────────────────────────────

    /// <summary>An app with inline secrets <c>old</c>, <c>recent</c> and <c>by-hand</c>; six revisions, newest first.</summary>
    private FakeProcessRunner WithSecrets(string secrets, params string?[] secretRefsNewestFirst)
    {
        var app = $$"""{ "name": "api", "id": "/x", "tags": { "deployify-managed-by": "deployify" }, "properties": { "configuration": { "secrets": {{secrets}} } } }""";
        var revisions = secretRefsNewestFirst.Select((name, i) => $$"""
            { "name": "r{{i}}", "properties": { "active": {{(i == 0 ? "true" : "false")}}, "createdTime": "2027-01-{{20 - i}}T00:00:00",
              "template": { "containers": [ { "env": [ {{(name is null ? "" : $$"""{ "name": "X", "secretRef": "{{name}}" }""")}} ] } ] } } }
            """);
        return Azure(null)
            .When(["containerapp", "list"], new ProcessResult(0, $"[{app}]", ""))
            .When(["containerapp", "show"], new ProcessResult(0, app, ""))
            .When(["revision", "list"], new ProcessResult(0, $"[{string.Join(",", revisions)}]", ""));
    }

    private string[]? DeployedSecrets()
        => _configuration.TryGetProperty("secrets", out var secrets) ? [.. secrets.EnumerateArray().Select(s => s.GetProperty("name").GetString()!)] : null;

    [Fact]
    public async Task SecretsOnlyOldRevisionsUsed_AreDropped_AndTheOthersKeptByName()
    {
        await ApplyAsync(WithSecrets("""[ { "name": "old" }, { "name": "recent" }, { "name": "by-hand" } ]""", null, null, null, null, "recent", "old"), Manifest());

        // Without their values, which az fills in; by-hand is a secret no revision's env uses, so not Deployify's.
        DeployedSecrets().ShouldBe(["recent", "by-hand"]);
        _configuration.GetProperty("secrets").GetRawText().ShouldNotContain("\"value\"");
    }

    [Fact]
    public async Task TheLastSecret_IsDroppedToo_OnceNoRecentRevisionUsesIt()
    {
        await ApplyAsync(WithSecrets("""[ { "name": "old" } ]""", null, null, null, null, null, "old"), Manifest());
        DeployedSecrets().ShouldBe([]);
    }

    [Fact]
    public async Task WhileARollbackMayNeedThem_SecretsAreLeftAlone()
    {
        await ApplyAsync(WithSecrets("""[ { "name": "recent" } ]""", "recent"), Manifest());
        DeployedSecrets().ShouldBeNull();
    }

    [Fact]
    public async Task ASpecWithSecrets_KeepsTheOnesARollbackNeeds()
    {
        var manifest = Manifest();
        manifest.Resources["api"].Env = new() { ["NEW"] = "{pw.value}" };
        manifest.Resources["pw"] = JsonSerializer.Deserialize<AspireResource>(
            """{ "type": "parameter.v0", "value": "{pw.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } }""")!;
        var config = Config();
        config.Parameters["pw"] = "s3cret";

        await ApplyAsync(WithSecrets("""[ { "name": "new" }, { "name": "recent" }, { "name": "old" } ]""", "recent", null, null, null, null, "old"), manifest, config);

        DeployedSecrets().ShouldBe(["new", "recent"]);
    }

    [Fact]
    public async Task WhenTheRevisionsCantBeRead_TheDeployFails_RatherThanDropASecret()
    {
        var fake = WithSecrets("""[ { "name": "old" } ]""").When(["revision", "list"], new ProcessResult(1, "", "timeout"));

        (await ApplyAsync(fake, Manifest())).Success.ShouldBeFalse();
        IndexOf(fake, "containerapp", "update").ShouldBe(-1);
    }
}
