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

/// <summary>The component files of <c>dapr.componentsPath</c> become components of the Container Apps environment.</summary>
public sealed class AcaDaprComponentTests : IDisposable
{
    private const string PubSub = """
        apiVersion: dapr.io/v1alpha1
        kind: Component
        metadata:
          name: pubsub
        spec:
          type: pubsub.azure.servicebus.queue
          version: v1
          initTimeout: 10s
          metadata:
          - name: namespaceName
            value: "shop.servicebus.windows.net"
          - name: maxActiveMessages
            value: 100
          - name: connectionString
            secretKeyRef:
              name: sb-connection
              key: sb-connection
        auth:
          secretStore: vault
        """;

    private const string Vault = """
        apiVersion: dapr.io/v1alpha1
        kind: Component
        metadata:
          name: vault
        spec:
          type: secretstores.azure.keyvault
          version: v1
          metadata:
          - name: vaultName
            value: shop
        scopes:
        - orders
        """;

    private const string Simple = """
        apiVersion: dapr.io/v1alpha1
        kind: Component
        metadata:
          name: pubsub
        spec:
          type: pubsub.redis
          version: v1
          metadata:
          - name: redisHost
            value: redis:6379
        """;

    private readonly AcaFixtures.TempDir _state = new();
    private readonly AcaFixtures.TempDir _output = new();
    private readonly List<(string Name, JsonElement Spec)> _set = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _state.Dispose();
        _output.Dispose();
    }

    private void ComponentFile(string name, string content)
    {
        var folder = Path.Combine(_state.Path, "components");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name), content);
    }

    /// <summary>Two services with Dapr (<c>orders</c>, <c>mail</c>) and one without.</summary>
    private static AspireManifest Manifest(bool dapr = true)
    {
        var manifest = new AspireManifest();
        foreach (var name in new[] { "orders", "mail", "web" })
        {
            manifest.Resources[name] = AcaFixtures.SingleService(name).Resources[name];
            if (dapr && name != "web")
            {
                manifest.Resources[name].Annotations = new Dictionary<string, string> { ["dapr/enabled"] = "true", ["dapr/app-id"] = name };
            }
        }

        return manifest;
    }

    private EnvironmentConfig Config(string? appPrefix = null, string componentsPath = "components")
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = appPrefix ?? "prod";
        config.StateDirectory = _state.Path;
        config.Dapr.ComponentsPath = componentsPath;
        if (appPrefix is not null)
        {
            var aca = ((JsonElement)config.TargetConfig["aca"]!).Deserialize<Dictionary<string, object?>>()!;
            aca["appPrefix"] = appPrefix;
            config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(aca);
        }

        return config;
    }

    private FakeProcessRunner Azure(string live = "[]")
        => new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["containerapp", "create"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/x"}""", ""))
            .When(["containerapp", "show"], new ProcessResult(0, """{"properties":{"latestRevisionName":"app--v1"}}""", ""))
            .When(["dapr-component", "list"], new ProcessResult(0, live, ""))
            .When(s => s.Args.Contains("dapr-component") && s.Args.Contains("set"), s =>
            {
                // The file is gone once the call returns.
                _set.Add((After(s, "--dapr-component-name"), JsonDocument.Parse(File.ReadAllText(After(s, "--yaml"))).RootElement.Clone()));
                return new ProcessResult(0, "", "");
            });

    private static string After(ProcessSpec spec, string option) => spec.Args[spec.Args.ToList().IndexOf(option) + 1];

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };

    private async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(FakeProcessRunner fake, EnvironmentConfig config, AspireManifest? manifest = null)
    {
        var target = Target(fake);
        await target.PlanAsync(manifest ?? Manifest(), config, _output.Path, Ct);
        return await target.ApplyAsync(manifest ?? Manifest(), config, _output.Path, Ct);
    }

    private static string[] Scopes(JsonElement spec) => [.. spec.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!)];

    private static string Live(string scopes, string host = "redis:6379") => $$"""
        [ { "name": "pubsub", "properties": { "componentType": "pubsub.redis", "version": "v1", "ignoreErrors": false, "initTimeout": "5s",
            "metadata": [ { "name": "redisHost", "value": "{{host}}" } ], "scopes": {{scopes}}, "secrets": null } } ]
        """;

    private async Task<string> ProblemAsync(string yaml)
    {
        ComponentFile("c.yaml", yaml);
        return (await Should.ThrowAsync<InvalidOperationException>(() => Target(Azure()).PlanAsync(Manifest(), Config(), _output.Path, Ct))).Message;
    }

    // ── conversion ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesTheComponentsOnce_SecretStoresFirst_BeforeTheApps()
    {
        ComponentFile("a-pubsub.yaml", PubSub);
        ComponentFile("b-vault.yml", Vault);
        ComponentFile("readme.md", "not a component");
        var fake = Azure();

        (await ApplyAsync(fake, Config())).ShouldAllBe(r => r.Success);

        _set.Select(s => s.Name).ShouldBe(["vault", "pubsub"]);
        fake.Calls.FindLastIndex(c => c.Args.Contains("dapr-component"))
            .ShouldBeLessThan(fake.Calls.FindIndex(c => c.Args.Take(2).SequenceEqual(["containerapp", "create"])));

        var pubsub = _set[1].Spec;
        pubsub.GetProperty("componentType").GetString().ShouldBe("pubsub.azure.servicebus.queue");
        pubsub.GetProperty("version").GetString().ShouldBe("v1");
        pubsub.GetProperty("initTimeout").GetString().ShouldBe("10s");
        pubsub.GetProperty("secretStoreComponent").GetString().ShouldBe("vault");
        pubsub.GetProperty("metadata").EnumerateArray().Select(m => m.GetRawText().Replace(" ", "").Replace("\n", "").Replace("\r", "")).ShouldBe([
            """{"name":"namespaceName","value":"shop.servicebus.windows.net"}""",
            """{"name":"maxActiveMessages","value":"100"}""",
            """{"name":"connectionString","secretRef":"sb-connection"}"""]);
    }

    [Fact]
    public async Task WithoutScopes_AComponentIsScopedToThisEnvironmentsDaprApps_AndScopesInTheFileAreKept()
    {
        ComponentFile("pubsub.yaml", PubSub + "\n---\n" + Vault);

        await ApplyAsync(Azure(), Config());

        Scopes(_set.Single(s => s.Name == "pubsub").Spec).ShouldBe(["mail", "orders"]);
        Scopes(_set.Single(s => s.Name == "vault").Spec).ShouldBe(["orders"]);
    }

    [Fact]
    public async Task WithAnAppPrefix_ScopesAreThePrefixedAppIds()
    {
        ComponentFile("pubsub.yaml", PubSub + "\n---\n" + Vault);

        await ApplyAsync(Azure(), Config("pr-42"));

        Scopes(_set.Single(s => s.Name == "pubsub").Spec).ShouldBe(["pr-42-mail", "pr-42-orders"]);
        Scopes(_set.Single(s => s.Name == "vault").Spec).ShouldBe(["pr-42-orders"]);
    }

    [Fact]
    public async Task WithoutADaprApp_OrAComponentsPath_AzureIsNotAsked()
    {
        ComponentFile("pubsub.yaml", Simple);
        var fake = Azure();
        await ApplyAsync(fake, Config(), Manifest(dapr: false));
        var config = Config();
        config.Dapr.ComponentsPath = null;
        await ApplyAsync(fake, config);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("dapr-component"));
    }

    [Fact]
    public async Task Generate_WritesThem_AndValidateReportsProblems()
    {
        ComponentFile("pubsub.yaml", Simple);
        var target = Target(Azure());

        var paths = await target.GenerateAsync(Manifest(), Config(), _output.Path, Ct);
        paths.ShouldContain(p => p.EndsWith("pubsub.daprcomponent.json"));

        var results = await target.ValidateAsync(Manifest(), Config(componentsPath: "missing"), _output.Path, Ct);
        results.Single(r => r.ArtifactName == "missing").Errors.Single().ShouldContain("doesn't exist");
    }

    // ── what Container Apps can't have ───────────────────────────────────────

    [Fact]
    public async Task AMissingFolder_StopsPlan()
        => (await Should.ThrowAsync<InvalidOperationException>(
                () => Target(Azure()).PlanAsync(Manifest(), Config(componentsPath: "/etc/no-such-dapr/components"), _output.Path, Ct)))
            .Message.ShouldContain("doesn't exist");

    [Fact]
    public async Task UnsupportedComponents_StopPlan_AndSayWhy()
    {
        (await ProblemAsync(Vault.Replace("secretstores.azure.keyvault", "secretstores.kubernetes"))).ShouldContain("doesn't support");
        (await ProblemAsync(PubSub.Replace("secretStore: vault", "secretStore: kubernetes"))).ShouldContain("auth.secretStore");
        (await ProblemAsync(PubSub.Replace("key: sb-connection", "key: other"))).ShouldContain("must be the same");
        (await ProblemAsync(Simple.Replace("value: redis:6379", "envRef: REDIS_HOST"))).ShouldContain("envRef");
        (await ProblemAsync(Simple + "\n---\n" + Simple)).ShouldContain("more than one");
        (await ProblemAsync("componentType: pubsub.redis")).ShouldContain("no 'kind'");
        (await ProblemAsync("kind: [")).ShouldContain("isn't valid YAML");
    }

    [Fact]
    public async Task OtherDaprKinds_AreLeftOut()
    {
        ComponentFile("pubsub.yaml", Simple);
        ComponentFile("sub.yaml", "apiVersion: dapr.io/v2alpha1\nkind: Subscription\nmetadata:\n  name: s\n");

        await ApplyAsync(Azure(), Config());

        _set.Select(s => s.Name).ShouldBe(["pubsub"]);
    }

    // ── components that exist ────────────────────────────────────────────────

    [Fact]
    public async Task AnUnchangedComponent_IsLeftAlone_AndNothingRestarts()
    {
        ComponentFile("pubsub.yaml", Simple);
        var fake = Azure(Live("""["orders","mail"]"""));

        await ApplyAsync(fake, Config());

        _set.ShouldBeEmpty();
        fake.Calls.ShouldNotContain(c => c.Args.Contains("restart"));
    }

    [Fact]
    public async Task AChangedComponent_IsUpdated_AndAppsWithoutANewRevisionRestart()
    {
        ComponentFile("pubsub.yaml", Simple);
        var fake = Azure(Live("""["orders","mail"]""", host: "old:6379"));

        (await ApplyAsync(fake, Config())).ShouldAllBe(r => r.Success);

        _set.Single().Spec.GetProperty("metadata")[0].GetProperty("value").GetString().ShouldBe("redis:6379");
        fake.Calls.Where(c => c.Args.Contains("restart")).Select(c => After(c, "--name")).Order().ShouldBe(["mail", "orders"]);
    }

    [Fact]
    public async Task APrEnvironment_JoinsItsBasesComponent()
    {
        ComponentFile("pubsub.yaml", Simple);

        await ApplyAsync(Azure(Live("""["mail","orders"]""")), Config("pr-42"));

        Scopes(_set.Single().Spec).ShouldBe(["mail", "orders", "pr-42-mail", "pr-42-orders"]);
    }

    [Theory]
    [InlineData("""["mail","orders"]""")]
    [InlineData("null")] // no scopes: every app uses it
    public async Task APrEnvironment_NeverChangesAComponentOthersUse(string scopes)
    {
        ComponentFile("pubsub.yaml", Simple);
        var fake = Azure(Live(scopes, host: "prod:6379"));

        var results = await ApplyAsync(fake, Config("pr-42"));

        _set.ShouldBeEmpty();
        results.Where(r => r.ServiceName != "web").ShouldAllBe(r => !r.Success && r.Error!.Contains("differs from this environment's file"));
        results.Single(r => r.ServiceName == "web").Success.ShouldBeTrue();
    }

    [Fact]
    public async Task APrEnvironment_CanChangeAComponentOnlyItUses()
    {
        ComponentFile("pubsub.yaml", Simple);

        await ApplyAsync(Azure(Live("""["pr-42-mail","pr-42-gone"]""", host: "old:6379")), Config("pr-42"));

        Scopes(_set.Single().Spec).ShouldBe(["pr-42-mail", "pr-42-orders"]);
    }

    [Fact]
    public async Task TheBase_CanChangeIt_AndPrEnvironmentsKeepTheirAccess()
    {
        ComponentFile("pubsub.yaml", Simple);

        await ApplyAsync(Azure(Live("""["mail","orders","pr-42-orders"]""", host: "old:6379")), Config());

        Scopes(_set.Single().Spec).ShouldBe(["mail", "orders", "pr-42-orders"]);
    }

    [Fact]
    public async Task AScopeTakenOutOfTheFile_IsTakenAway()
    {
        ComponentFile("pubsub.yaml", Simple + "\nscopes:\n- orders\n");

        await ApplyAsync(Azure(Live("""["mail","orders"]""")), Config());

        Scopes(_set.Single().Spec).ShouldBe(["orders"]);
    }

    [Fact]
    public async Task AnUnscopedComponent_StaysUnscoped()
    {
        ComponentFile("pubsub.yaml", Simple);

        await ApplyAsync(Azure(Live("[]", host: "old:6379")), Config());

        _set.Single().Spec.TryGetProperty("scopes", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task WhenAzureCantBeAsked_NoComponentIsWritten_AndTheDaprAppsFail()
    {
        ComponentFile("pubsub.yaml", Simple);
        var fake = Azure().When(["dapr-component", "list"], new ProcessResult(1, "", "timeout"));

        var results = await ApplyAsync(fake, Config());

        _set.ShouldBeEmpty();
        results.Single(r => r.ServiceName == "orders").Success.ShouldBeFalse();
    }
}
