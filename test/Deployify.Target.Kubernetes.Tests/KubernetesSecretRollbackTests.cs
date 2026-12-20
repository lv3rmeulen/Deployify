using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// A rollback puts Vault's and Key Vault's values back: the journal records their versions, and the
/// old values are written back as the newest version.
/// </summary>
public sealed class KubernetesSecretRollbackTests
{
    private const string VaultEntry = "/v1/secret/data/deployify/shop/api";
    private const string OldSecret = "Old-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake, FakeVaultHandler? vault = null, FakeKeyVault? keyVault = null) => new(
        Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
    {
        Processes = fake,
        VaultClientFactory = c => new VaultClient(new Uri(c.Address!), c.Token!, handler: vault ?? new FakeVaultHandler()),
        KeyVaultClientFactory = _ => keyVault ?? new FakeKeyVault()
    };

    private static string Deployment(long generation, int rolloutRevision)
        => new JsonObject
        {
            ["metadata"] = new JsonObject
            {
                ["name"] = "api", ["generation"] = generation,
                ["annotations"] = new JsonObject { ["deployment.kubernetes.io/revision"] = rolloutRevision.ToString() }
            },
            ["spec"] = new JsonObject { ["replicas"] = 2 },
            ["status"] = new JsonObject { ["observedGeneration"] = generation, ["replicas"] = 2, ["availableReplicas"] = 2 }
        }.ToJsonString();

    /// <summary>A Vault whose entry is at <paramref name="current"/>; version 4 holds the old password unless <paramref name="oldGone"/>.</summary>
    private static FakeVaultHandler Vault(int current, bool oldGone = false) => new()
    {
        Respond = (req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == VaultEntry)
            {
                var asked = req.RequestUri.Query == "?version=4" ? 4 : current;
                if (asked == 4 && oldGone)
                {
                    return FakeVaultHandler.Json("{}", HttpStatusCode.NotFound);
                }

                var value = asked == 4 ? OldSecret : SecretManifests.Secret;
                return FakeVaultHandler.Json("{\"data\":{\"data\":{\"pg-password\":\"" + value + "\"},\"metadata\":{\"version\":" + asked + "}}}");
            }

            return req.Method == HttpMethod.Post
                ? FakeVaultHandler.Json("{\"data\":{\"version\":" + (current + 1) + "}}")
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    };

    /// <summary>A snapshot from an earlier run (nothing in memory): the Deployment was at generation 4, rollout revision 3.</summary>
    private static ServiceSnapshot Snapshot(params (string Key, string Value)[] data)
    {
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "4" };
        snapshot.Data["namespace"] = "shop-api";
        snapshot.Data["rolloutRevision"] = "3";
        foreach (var (key, value) in data)
        {
            snapshot.Data[key] = value;
        }

        return snapshot;
    }

    private static bool Restarted(FakeProcessRunner fake)
        => fake.Calls.Any(c => c.Args.SequenceEqual(new[] { "rollout", "restart", "deployment/api", "-n", "shop-api" }));

    private static IEnumerable<(HttpMethod Method, string Path, string? Body)> Writes(FakeVaultHandler vault)
        => vault.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == VaultEntry);

    // ── Vault ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Capture_RecordsTheVaultVersion_NotTheValues()
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(4, 3)));

        var snapshot = await Target(fake, Vault(current: 4)).CaptureAsync(
            SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Vault), "api", Ct);

        snapshot.Data["vaultVersion"].ShouldBe("4");
        snapshot.Data.Values.ShouldAllBe(v => !v.Contains(SecretManifests.Secret));
    }

    [Fact]
    public async Task Restore_WritesTheRecordedVaultVersionBack_AndRestartsThePods()
    {
        // The rollout only changed the secret: the apply restarted the pods without a new template
        // revision to undo, so the rollback must restart them itself.
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(6, 3)));
        var vault = Vault(current: 5);

        await Target(fake, vault).RestoreAsync(SecretManifests.Config(SecretBackendType.Vault), Snapshot(("vaultVersion", "4")), Ct);

        var body = JsonNode.Parse(Writes(vault).ShouldHaveSingleItem().Body!)!;
        body["data"]!["pg-password"]!.GetValue<string>().ShouldBe(OldSecret);
        body["options"]!["cas"]!.GetValue<int>().ShouldBe(5, "a write made meanwhile must fail, not be overwritten");
        Restarted(fake).ShouldBeTrue();
    }

    [Fact]
    public async Task Restore_WithATemplateToUndo_LetsTheUndoReplaceThePods()
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(6, 4)));
        var vault = Vault(current: 5);

        await Target(fake, vault).RestoreAsync(SecretManifests.Config(SecretBackendType.Vault), Snapshot(("vaultVersion", "4")), Ct);

        Writes(vault).ShouldHaveSingleItem();
        var write = vault.Requests.FindIndex(r => r.Method == HttpMethod.Post && r.Path == VaultEntry);
        write.ShouldBeGreaterThanOrEqualTo(0);
        fake.Calls.ShouldContain(c => c.Args.Contains("undo"));
        Restarted(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task Restore_LeavesAnUnchangedVaultEntryAlone()
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(6, 3)));
        var vault = Vault(current: 4);

        await Target(fake, vault).RestoreAsync(SecretManifests.Config(SecretBackendType.Vault), Snapshot(("vaultVersion", "4")), Ct);

        Writes(vault).ShouldBeEmpty();
        Restarted(fake).ShouldBeFalse();
    }

    [Fact]
    public async Task Restore_FailsWhenTheRecordedVersionIsGone()
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(6, 3)));
        var vault = Vault(current: 5, oldGone: true);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Target(fake, vault).RestoreAsync(SecretManifests.Config(SecretBackendType.Vault), Snapshot(("vaultVersion", "4")), Ct));

        ex.Message.ShouldContain("no longer has version 4");
        Writes(vault).ShouldBeEmpty();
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
    public async Task KeyVault_CaptureThenRestore_WritesTheOldValueBack()
    {
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok(Deployment(4, 3)));
        var keyVault = new FakeKeyVault();
        var config = KeyVaultConfig();
        var target = Target(fake, keyVault: keyVault);
        // The value before the rollout, as an earlier apply wrote it.
        await target.SyncSecretsAsync(await ServiceAsync(config), config, new FakeCluster(), Ct);
        var name = keyVault.Secrets.Keys.ShouldHaveSingleItem();
        keyVault.Secrets[name] = (OldSecret, keyVault.Secrets[name].Version, keyVault.Secrets[name].Tags);
        keyVault.History[(name, keyVault.Secrets[name].Version)] = OldSecret;

        var snapshot = await target.CaptureAsync(SecretManifests.Manifest(), config, "api", Ct);
        await target.SyncSecretsAsync(await ServiceAsync(config), config, new FakeCluster(), Ct); // the rollout's new value
        keyVault.Secrets[name].Value.ShouldBe(SecretManifests.Secret);

        await Target(fake.When(["get", "deployment", "api"], Ok(Deployment(6, 3))), keyVault: keyVault)
            .RestoreAsync(config, snapshot, Ct);

        JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot.Data["keyVaultVersions"])!.Keys.ShouldBe([name]);
        keyVault.Secrets[name].Value.ShouldBe(OldSecret);
        keyVault.Secrets[name].Tags[Deployify.Core.SecretBackends.KeyVault.KeyVaultSecrets.AppTag].ShouldBe("api");
        Restarted(fake).ShouldBeTrue();
    }

    private static async Task<KubernetesServiceManifest> ServiceAsync(EnvironmentConfig config)
        => (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");
}
