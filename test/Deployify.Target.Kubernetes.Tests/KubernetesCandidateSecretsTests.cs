using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.Vault;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// A canary or blue-green candidate reads the new secrets from its own copy; the running pods keep
/// theirs until promotion, so an aborted rollout leaves them as they were.
/// </summary>
public sealed class KubernetesCandidateSecretsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static KubernetesDeploymentTarget Target(
        FakeProcessRunner fake, FakeVaultHandler? vault = null, ILogger<KubernetesDeploymentTarget>? logger = null) => new(
        Substitute.For<IPublisher>(), logger ?? NullLogger<KubernetesDeploymentTarget>.Instance)
    {
        Processes = fake,
        VaultClientFactory = c => new VaultClient(new Uri(c.Address!), c.Token!, handler: vault ?? new FakeVaultHandler())
    };

    private static RolloutStrategy Canary()
        => RolloutStrategies.For(new EnvironmentConfig { Rollout = new RolloutConfig { Strategy = RolloutStrategyKind.Canary } }, "api");

    private static string Deployment(string name)
        => new JsonObject
        {
            ["metadata"] = new JsonObject { ["name"] = name, ["generation"] = 4 },
            ["spec"] = new JsonObject { ["replicas"] = 2 },
            ["status"] = new JsonObject { ["observedGeneration"] = 4, ["replicas"] = 2, ["updatedReplicas"] = 2, ["availableReplicas"] = 2 }
        }.ToJsonString();

    private static FakeProcessRunner Cluster()
        => new FakeProcessRunner()
            .When(["get", "deployment", "api"], Ok(Deployment("api")))
            .When(["get", "service", "api"], Ok("""{"spec":{"selector":{"app":"api"}}}"""));

    private static Task<AppliedRevision> StartAsync(KubernetesDeploymentTarget target, EnvironmentConfig config)
        => target.StartCandidateAsync(SecretManifests.Manifest(), config, "out", "api", Canary(),
            new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "4" }, Ct);

    private static string[] Applied(FakeProcessRunner fake)
        => fake.Calls.Where(c => c.Args.Contains("apply") && c.Stdin is not null).Select(c => c.Stdin!.ReplaceLineEndings("\n")).ToArray();

    [Theory]
    [InlineData(SecretBackendType.Inline)]
    [InlineData(SecretBackendType.KubernetesSecret)]
    public async Task Start_WritesACopyOfTheSecret_AndLeavesTheServicesOwn(SecretBackendType backend)
    {
        var fake = Cluster();

        var started = await StartAsync(Target(fake), SecretManifests.Config(backend));

        started.Success.ShouldBeTrue(started.Error);
        var applied = Applied(fake);
        var copy = applied.Where(y => y.Contains("api-secrets-candidate") && y.Contains("Secret") && !y.Contains("kind: Deployment"))
            .ShouldHaveSingleItem();
        copy.ShouldContain("deployify/candidate-of");
        applied.ShouldNotContain(y => y.Contains("\"name\":\"api-secrets\"") || y.Contains("name: api-secrets\n"),
            "the running pods' Secret is written at promotion");

        var canary = applied.Single(y => y.Contains("kind: Deployment"));
        canary.ShouldContain("name: api-secrets-candidate");
        canary.ShouldNotContain("name: api-secrets\n");
    }

    [Fact]
    public async Task Start_UnderVault_WritesTheCandidatePath_AndPointsTheCandidateAtIt()
    {
        var fake = Cluster();
        var vault = new FakeVaultHandler { Respond = (_, _) => FakeVaultHandler.Json("{\"data\":{\"version\":1}}") };
        var config = SecretManifests.Config(SecretBackendType.Vault);

        var started = await StartAsync(Target(fake, vault), config);

        started.Success.ShouldBeTrue(started.Error);
        vault.Requests.ShouldContain(r => r.Method == HttpMethod.Post && r.Path == "/v1/secret/data/deployify/shop/api/_candidate");
        vault.Requests.ShouldNotContain(r => r.Method == HttpMethod.Post && r.Path == "/v1/secret/data/deployify/shop/api");
        var policy = JsonNode.Parse(vault.Requests.Single(r => r.Path == "/v1/sys/policies/acl/shop-api").Body!)!["policy"]!.GetValue<string>();
        policy.ShouldContain("path \"secret/data/deployify/shop/api\" {");
        policy.ShouldContain("path \"secret/data/deployify/shop/api/_candidate\" {");

        var canary = Applied(fake).Single(y => y.Contains("kind: Deployment"));
        canary.ShouldContain("agent-inject-secret-appsettings.secrets.json: \"secret/data/deployify/shop/api/_candidate\"");
        config.Secrets.References.ShouldBeEmpty("the service's references change at promotion");
    }

    [Fact]
    public async Task Finish_DeletesTheVaultCandidate()
    {
        var vault = new FakeVaultHandler();

        await Target(Cluster(), vault).FinishAsync(SecretManifests.Config(SecretBackendType.Vault), "api", "api-canary", Ct);

        vault.Requests.ShouldContain(r => r.Method == HttpMethod.Delete && r.Path == "/v1/secret/metadata/deployify/shop/api/_candidate");
    }

    [Fact]
    public async Task Restore_DeletesTheCandidateSecretAndVaultEntry()
    {
        var fake = Cluster();
        var vault = new FakeVaultHandler();

        await Target(fake, vault).RestoreAsync(SecretManifests.Config(SecretBackendType.Vault),
            new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "4" }, Ct);

        fake.Calls.ShouldContain(c => c.Args.SequenceEqual(new[] { "delete", "secret", "api-secrets-candidate", "-n", "shop-api", "--ignore-not-found" }));
        vault.Requests.ShouldContain(r => r.Method == HttpMethod.Delete && r.Path == "/v1/secret/metadata/deployify/shop/api/_candidate");
    }

    [Fact]
    public async Task Promote_WritesTheServicesSecret_AndRestartsWhenItChanged()
    {
        using var dir = new TempDir();
        var config = SecretManifests.Config(SecretBackendType.KubernetesSecret);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(SecretManifests.Manifest(), config, cfg, Ct)).Single(s => s.ServiceName == "api");
        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var fake = Cluster()
            // The stable Secret already holds other values, so the apply gives it a new version.
            .When(["get", "secret", "api-secrets"], Ok("""{"data":{"pg-password":"b2xkLXB3"}}"""))
            .When(["get", "secret", "api-secrets", "-n", "shop-api", "--ignore-not-found", "-o", "jsonpath={.metadata.resourceVersion}"], Ok("7"))
            .When(c => c.Args.Contains("--server-side"), _ => Ok("8"));

        await Target(fake).PromoteAsync(SecretManifests.Manifest(), config, dir.Path, "api", "api-canary", Ct);

        var apply = fake.Calls.FindIndex(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("\"name\":\"api-secrets\""));
        var restart = fake.Calls.FindIndex(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/api", "-n", "shop-api" }));
        apply.ShouldBeGreaterThanOrEqualTo(0);
        restart.ShouldBeGreaterThan(apply);
    }

    [Fact]
    public async Task Promote_RestartsWhenTheInlineSecretGotANewVersion()
    {
        using var dir = new TempDir();
        var config = SecretManifests.Config(SecretBackendType.Inline);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(SecretManifests.Manifest(), config, cfg, Ct)).Single(s => s.ServiceName == "api");
        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var version = "7";
        var fake = Cluster()
            .When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}") && c.Args.Contains("api-secrets"), _ => Ok(version))
            .When(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("\"name\":\"api-secrets\""), _ => { version = "8"; return Ok(version); });

        await Target(fake).PromoteAsync(SecretManifests.Manifest(), config, dir.Path, "api", "api-canary", Ct);

        fake.Calls.ShouldContain(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/api", "-n", "shop-api" }));
    }

    [Fact]
    public async Task Promote_SaysWhyThePodsCouldNotBeRestarted()
    {
        using var dir = new TempDir();
        var config = SecretManifests.Config(SecretBackendType.KubernetesSecret);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(SecretManifests.Manifest(), config, cfg, Ct)).Single(s => s.ServiceName == "api");
        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var fake = Cluster()
            .When(["get", "secret", "api-secrets"], Ok("""{"data":{"pg-password":"b2xkLXB3"}}"""))
            .When(["get", "secret", "api-secrets", "-n", "shop-api", "--ignore-not-found", "-o", "jsonpath={.metadata.resourceVersion}"], Ok("7"))
            .When(c => c.Args.Contains("--server-side"), _ => Ok("8"))
            .When(["rollout", "restart"], new ProcessResult(1, "", "deployments.apps \"api\" is forbidden\n"));
        var logger = Substitute.For<ILogger<KubernetesDeploymentTarget>>();

        await Target(fake, logger: logger).PromoteAsync(SecretManifests.Manifest(), config, dir.Path, "api", "api-canary", Ct);

        logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log) && c.GetArguments()[0] is LogLevel.Warning)
            .Select(c => c.GetArguments()[2]!.ToString())
            .ShouldContain("Secrets of api changed but its pods could not be restarted: deployments.apps \"api\" is forbidden");
    }

    [Fact]
    public async Task Promote_LeavesPodsAloneWhenNothingChanged()
    {
        using var dir = new TempDir();
        var config = SecretManifests.Config(SecretBackendType.Inline);
        var cfg = KubernetesDeploymentTarget.GetConfig(config);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(SecretManifests.Manifest(), config, cfg, Ct)).Single(s => s.ServiceName == "api");
        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var fake = Cluster().When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}"), _ => Ok("7"));

        await Target(fake).PromoteAsync(SecretManifests.Manifest(), config, dir.Path, "api", "api-canary", Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("rollout"));
    }

    /// <summary>A cluster whose inline Secret <c>api-secrets</c> has <paramref name="before"/> as its version until Deployify server-side applies it, and <paramref name="after"/> then.</summary>
    private static FakeProcessRunner InlineCluster(string? before, string after)
    {
        var version = before;
        return Cluster()
            .When(c => c.Args.Contains("jsonpath={.metadata.resourceVersion}") && c.Args.Contains("api-secrets"), _ => Ok(version ?? ""))
            .When(c => c.Args.Contains("--server-side") && c.Stdin!.Contains("\"name\":\"api-secrets\""),
                _ => { version = after; return Ok(after); });
    }

    private static async Task<string> GenerateInlineAsync(TempDir dir)
    {
        var config = SecretManifests.Config(SecretBackendType.Inline);
        var generator = new KubernetesManifestGenerator();
        foreach (var svc in await generator.GenerateAsync(SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct))
        {
            await generator.WriteYamlAsync(svc, dir.Path, Ct);
        }

        return dir.Path;
    }

    private static bool Restarted(FakeProcessRunner fake)
        => fake.Calls.Any(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/api", "-n", "shop-api" }));

    [Theory]
    [InlineData("7", "8", true)]
    [InlineData("7", "7", false)]
    [InlineData(null, "1", false)]
    public async Task ApplyService_RestartsWhenTheInlineSecretChanged(string? before, string after, bool restarts)
    {
        using var dir = new TempDir();
        var fake = InlineCluster(before, after);

        var applied = await Target(fake).ApplyServiceAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Inline),
            await GenerateInlineAsync(dir), "api", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        Restarted(fake).ShouldBe(restarts);
    }

    [Fact]
    public async Task Apply_RestartsWhenTheInlineSecretChanged()
    {
        using var dir = new TempDir();
        var fake = InlineCluster("7", "8");

        var results = await Target(fake).ApplyAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Inline),
            await GenerateInlineAsync(dir), Ct);

        results.ShouldAllBe(r => r.Success);
        Restarted(fake).ShouldBeTrue();
    }
}
