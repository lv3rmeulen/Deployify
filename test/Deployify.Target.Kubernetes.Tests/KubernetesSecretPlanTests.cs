using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.Vault;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// plan shows a change to secrets that aren't in the generated files: apply writes them where
/// the backend keeps them, and restarts the pods.
/// </summary>
public sealed class KubernetesSecretPlanTests
{
    private const string Old = "Old-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static KubernetesDeploymentTarget Target(
        FakeProcessRunner? fake = null, FakeVaultHandler? vault = null, FakeKeyVault? keyVault = null) => new(
        Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
    {
        Processes = fake ?? new FakeProcessRunner(),
        VaultClientFactory = c => new VaultClient(new Uri(c.Address!), c.Token!, handler: vault ?? new FakeVaultHandler()),
        KeyVaultClientFactory = _ => keyVault ?? new FakeKeyVault()
    };

    private static async Task<KubernetesServiceManifest> ServiceAsync(EnvironmentConfig config, string name)
        => (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == name);

    private static Dictionary<string, SensitiveValue> Data(string value) => new() { ["pg-password"] = new(value) };

    // ── KubernetesSecret, and containers under Vault: a Secret Deployify applies ──

    [Theory]
    [InlineData(SecretBackendType.KubernetesSecret, "api")]
    [InlineData(SecretBackendType.Vault, "pg")]
    public async Task AnOutOfBandSecret_WithANewValue_IsAChange(SecretBackendType backend, string service)
    {
        var config = SecretManifests.Config(backend);
        var svc = await ServiceAsync(config, service);
        var cluster = new FakeCluster();
        cluster.Secrets[$"{svc.Namespace}/{service}-secrets"] = Data(Old);

        var change = await Target().DescribeSecretChangeAsync(svc, config, cluster, Ct);

        change.ShouldBe($"~ Secret {service}-secrets: pg-password changed");
    }

    [Fact]
    public async Task AnOutOfBandSecret_ThatIsUpToDate_IsNoChange()
    {
        var config = SecretManifests.Config(SecretBackendType.KubernetesSecret);
        var svc = await ServiceAsync(config, "api");
        var cluster = new FakeCluster();
        cluster.Secrets["shop-api/api-secrets"] = Data(SecretManifests.Secret);

        (await Target().DescribeSecretChangeAsync(svc, config, cluster, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task AMissingSecret_IsCreated()
    {
        var config = SecretManifests.Config(SecretBackendType.KubernetesSecret);

        var change = await Target().DescribeSecretChangeAsync(await ServiceAsync(config, "api"), config, new FakeCluster(), Ct);

        change.ShouldBe("+ Secret api-secrets: created with pg-password");
    }

    // ── Key Vault ─────────────────────────────────────────────────────────────

    private static EnvironmentConfig KeyVaultConfig()
    {
        var config = SecretManifests.Config(SecretBackendType.KeyVault);
        config.Secrets.KeyVault.VaultName = "shop-kv";
        config.Secrets.KeyVault.TenantId = "11111111-2222-3333-4444-555555555555";
        config.Secrets.KeyVault.ClientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        return config;
    }

    [Fact]
    public async Task KeyVault_NamesTheChangedSecret_WithoutItsValue()
    {
        var config = KeyVaultConfig();
        var svc = await ServiceAsync(config, "api");
        var name = svc.KeyVaultObjectNames["pg-password"];
        var keyVault = new FakeKeyVault();
        keyVault.Secrets[name] = (Old, "v1", new Dictionary<string, string>());

        var change = await Target(keyVault: keyVault).DescribeSecretChangeAsync(svc, config, new FakeCluster(), Ct);

        change.ShouldBe($"~ Key Vault secret {name}: pg-password changed");
        change!.ShouldNotContain(Old);
    }

    [Fact]
    public async Task KeyVault_AMissingSecret_IsCreated()
    {
        var config = KeyVaultConfig();
        var svc = await ServiceAsync(config, "api");

        var change = await Target().DescribeSecretChangeAsync(svc, config, new FakeCluster(), Ct);

        change.ShouldBe($"+ Key Vault secret {svc.KeyVaultObjectNames["pg-password"]}: created (pg-password)");
    }

    // ── Vault, for projects ───────────────────────────────────────────────────

    private static FakeVaultHandler Vault(string? value) => new()
    {
        Respond = (req, _) => value is null
            ? FakeVaultHandler.Json("{}", HttpStatusCode.NotFound)
            : FakeVaultHandler.Json("{\"data\":{\"data\":{\"pg-password\":\"" + value + "\"},\"metadata\":{\"version\":3}}}")
    };

    [Fact]
    public async Task Vault_ComparesTheServicesEntry()
    {
        var config = SecretManifests.Config(SecretBackendType.Vault);
        var svc = await ServiceAsync(config, "api");

        var change = await Target(vault: Vault(Old)).DescribeSecretChangeAsync(svc, config, new FakeCluster(), Ct);

        change.ShouldBe("~ Vault secret/deployify/shop/api: pg-password changed");
        (await Target(vault: Vault(SecretManifests.Secret)).DescribeSecretChangeAsync(svc, config, new FakeCluster(), Ct)).ShouldBeNull();
        (await Target(vault: Vault(null)).DescribeSecretChangeAsync(svc, config, new FakeCluster(), Ct))
            .ShouldBe("+ Vault secret/deployify/shop/api: created with pg-password");
    }

    // ── plan and diff (one comparison) ────────────────────────────────────

    [Fact]
    public async Task PlanAndDiff_ReportAServiceWhoseOnlyChangeIsASecret_AsChanged()
    {
        // kubectl diff finds the files identical; the Secret apply writes out of band has an old value.
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], Ok(KubernetesNamespaceList.Json(("shop-api", "api"), ("shop-pg", "pg"))))
            .When(["get", "secret", "api-secrets", "-n", "shop-api", "-o", "json"],
                Ok("{\"metadata\":{},\"data\":{\"pg-password\":\"" + Convert.ToBase64String("Old-pw"u8.ToArray()) + "\"}}"));
        using var dir = new TempDir();

        var entries = await Target(fake).DiffAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.KubernetesSecret), dir.Path, Ct);

        var api = entries.Single(e => e.ServiceName == "api");
        api.Kind.ShouldBe(DiffKind.Changed);
        api.NewValue.ShouldBe("~ Secret api-secrets: pg-password changed");
    }

    [Fact]
    public async Task PlanAndDiff_ReportAnUnreadableBackend_AsUnknown()
    {
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], Ok(KubernetesNamespaceList.Json(("shop-api", "api"), ("shop-pg", "pg"))));
        var vault = new FakeVaultHandler { Respond = (_, _) => FakeVaultHandler.Json("{}", HttpStatusCode.Forbidden) };
        using var dir = new TempDir();

        var entries = await Target(fake, vault).DiffAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Vault), dir.Path, Ct);

        var api = entries.Single(e => e.ServiceName == "api");
        api.Kind.ShouldBe(DiffKind.Unknown);
        api.Reason.ShouldStartWith("could not read its secrets:");
    }
}
