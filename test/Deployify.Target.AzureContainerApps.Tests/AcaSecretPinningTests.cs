using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// Key Vault secrets pinned per revision: a changed secret makes a new revision, which a canary runs next
/// to the stable revision, and the revisions before it keep the values they were deployed with.
/// </summary>
public sealed class AcaSecretPinningTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ManifestJson = """
        {
          "resources": {
            "pg-password": {
              "type": "parameter.v0",
              "value": "{pg-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "api": {
              "type": "container.v0",
              "image": "api:1",
              "env": { "ConnectionStrings__db": "Host=pg;Password={pg-password.value}" },
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 } }
            }
          }
        }
        """;

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>(ManifestJson)!;

    private static EnvironmentConfig Config(string password, SecretBackendType backend = SecretBackendType.KeyVault)
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = "prod";
        config.Parameters["pg-password"] = password;
        config.Secrets.Backend = backend;
        config.Secrets.KeyVault.VaultName = "shop-kv";
        config.Secrets.KeyVault.IdentityResourceId = "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/apps";
        return config;
    }

    /// <summary>A fake Azure where the app runs <paramref name="secrets"/>, used by <paramref name="revisions"/>; it keeps the spec each deploy sends.</summary>
    private sealed class Azure
    {
        public FakeProcessRunner Runner { get; }

        public List<JsonObject> Deployed { get; } = [];

        public Azure(JsonArray? secrets = null, JsonArray? revisions = null)
        {
            var exists = secrets is not null;
            var app = new JsonObject
            {
                ["name"] = "api", ["id"] = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/api",
                ["properties"] = new JsonObject { ["configuration"] = new JsonObject { ["secrets"] = secrets?.DeepClone() } }
            }.ToJsonString();
            Runner = new FakeProcessRunner()
                .When(["containerapp", "list"], new ProcessResult(0, exists ? $"[{app}]" : "[]", ""))
                .When(["containerapp", "show"], exists
                    ? new ProcessResult(0, app, "")
                    : new ProcessResult(3, "", "(ResourceNotFound) The Resource 'Microsoft.App/containerApps/api' was not found."))
                .When(["revision", "list"], new ProcessResult(0, (revisions ?? []).ToJsonString(), ""))
                .When(s => s.Args.Contains("--yaml"), s =>
                {
                    // The spec is a temp file, gone after the call: read it now.
                    var path = s.Args[s.Args.ToList().IndexOf("--yaml") + 1];
                    Deployed.Add(JsonNode.Parse(File.ReadAllText(path))!.AsObject());
                    return new ProcessResult(0, app, "");
                });
        }
    }

    private static async Task<(FakeKeyVault Vault, AcaDeploymentTarget Target)> ApplyAsync(
        Azure azure, EnvironmentConfig config, AcaFixtures.TempDir dir, FakeKeyVault? vault = null)
    {
        vault ??= new FakeKeyVault();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance)
        {
            Runner = azure.Runner, KeyVaultClientFactory = _ => vault
        };
        await target.GenerateAsync(Manifest(), config, dir.Path, Ct);
        (await target.ApplyAsync(Manifest(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);
        return (vault, target);
    }

    private static JsonArray Secrets(JsonObject spec) => spec["properties"]!["configuration"]!["secrets"]!.AsArray();

    private static string SecretRef(JsonObject spec)
        => spec["properties"]!["template"]!["containers"]![0]!["env"]!.AsArray()
            .Single(e => e!["name"]!.GetValue<string>() == "ConnectionStrings__db")!["secretRef"]!.GetValue<string>();

    private static JsonObject Revision(string name, string secretRef, bool active, string created) => new()
    {
        ["name"] = name,
        ["properties"] = new JsonObject
        {
            ["active"] = active, ["createdTime"] = created,
            ["template"] = new JsonObject
            {
                ["containers"] = new JsonArray(new JsonObject
                {
                    ["env"] = new JsonArray(new JsonObject { ["name"] = "ConnectionStrings__db", ["secretRef"] = secretRef })
                })
            }
        }
    };

    private static JsonObject KeyVaultSecret(string name, string url) => new()
    {
        ["name"] = name, ["keyVaultUrl"] = url, ["identity"] = "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ManagedIdentity/userAssignedIdentities/apps"
    };

    [Fact]
    public async Task TheDeployedSpec_PinsEachSecretToItsKeyVaultVersion()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();

        var (vault, _) = await ApplyAsync(azure, Config("first-pw"), dir);

        var spec = azure.Deployed.ShouldHaveSingleItem();
        var version = vault.Secrets["deployify-prod-api-connectionstrings-db"].Version;
        var secret = Secrets(spec).ShouldHaveSingleItem()!;
        secret["name"]!.GetValue<string>().ShouldBe($"connectionstrings--db-{version}");
        secret["keyVaultUrl"]!.GetValue<string>().ShouldBe($"https://shop-kv.vault.azure.net/secrets/deployify-prod-api-connectionstrings-db/{version}");
        SecretRef(spec).ShouldBe($"connectionstrings--db-{version}");

        // What plan wrote stays version-less: the pinned copy only exists for the deploy.
        File.ReadAllText(Path.Combine(dir.Path, "api.containerapp.json")).ShouldNotContain($"/{version}\"");
    }

    [Fact]
    public async Task AChangedSecret_IsANewSecretName_SoANewRevision_AndTheRunningRevisionKeepsItsOwn()
    {
        using var dir = new AcaFixtures.TempDir();
        var vault = new FakeKeyVault();
        var first = new Azure();
        await ApplyAsync(first, Config("first-pw"), dir, vault);
        var running = Secrets(first.Deployed[0])[0]!.AsObject();
        var runningName = running["name"]!.GetValue<string>();

        // The app now runs that secret, in its active revision.
        var second = new Azure(
            new JsonArray(KeyVaultSecret(runningName, running["keyVaultUrl"]!.GetValue<string>())),
            new JsonArray(Revision("api--v1", runningName, active: true, "2026-12-01T10:00:00Z")));
        await ApplyAsync(second, Config("second-pw"), dir, vault);

        var spec = second.Deployed.ShouldHaveSingleItem();
        SecretRef(spec).ShouldNotBe(runningName);
        Secrets(spec).Select(s => s!["name"]!.GetValue<string>()).ShouldBe([SecretRef(spec), runningName], ignoreOrder: true);
        second.Runner.Calls.ShouldNotContain(c => c.Args.Contains("restart"));
    }

    [Fact]
    public async Task SecretsOfRecentRevisions_StayForARollback_AndOlderOnesGo()
    {
        using var dir = new AcaFixtures.TempDir();
        var secrets = new JsonArray();
        var revisions = new JsonArray();
        for (var i = 1; i <= AcaDeploymentTarget.RevisionsKeepingSecrets + 2; i++)
        {
            secrets.Add(KeyVaultSecret($"connectionstrings--db-old{i}", $"https://shop-kv.vault.azure.net/secrets/x/old{i}"));
            revisions.Add(Revision($"api--v{i}", $"connectionstrings--db-old{i}", active: i == 1, $"2026-12-{i:00}T10:00:00Z"));
        }

        var azure = new Azure(secrets, revisions);
        await ApplyAsync(azure, Config("new-pw"), dir);

        var names = Secrets(azure.Deployed.ShouldHaveSingleItem()).Select(s => s!["name"]!.GetValue<string>()).ToList();
        // The newest ones (v7 down to v3), and v1, which is still active; not v2.
        foreach (var kept in new[] { 7, 6, 5, 4, 3, 1 })
        {
            names.ShouldContain($"connectionstrings--db-old{kept}");
        }

        names.ShouldNotContain("connectionstrings--db-old2");
    }

    [Fact]
    public async Task InlineSecrets_AreDeployedAsGenerated()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();

        await ApplyAsync(azure, Config("inline-pw", SecretBackendType.Inline), dir);

        var spec = azure.Deployed.ShouldHaveSingleItem();
        Secrets(spec).ShouldHaveSingleItem()!["name"]!.GetValue<string>().ShouldBe("connectionstrings--db");
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("revision") && c.Args.Contains("list"));
    }
}
