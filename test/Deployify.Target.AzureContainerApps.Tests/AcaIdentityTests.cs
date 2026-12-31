using System;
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
/// The system-assigned identity only exists once the app does, so a new app is created with a placeholder
/// image first, and its identity is given access to the registry and the vault before the real deploy.
/// </summary>
public sealed class AcaIdentityTests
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

    private const string VaultId = "/subscriptions/s/resourceGroups/rg/providers/Microsoft.KeyVault/vaults/shop-kv";
    private const string RegistryId = "/subscriptions/s/resourceGroups/rg/providers/Microsoft.ContainerRegistry/registries/shopacr";

    private static EnvironmentConfig Config(string? acr = null, string? acrIdentity = null, string? vaultIdentity = null)
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = "prod";
        config.Parameters["pg-password"] = "pw";
        config.Secrets.Backend = SecretBackendType.KeyVault;
        config.Secrets.KeyVault.VaultName = "shop-kv";
        config.Secrets.KeyVault.IdentityResourceId = vaultIdentity;
        if (acr is not null)
        {
            config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(new AcaTargetConfig
            {
                SubscriptionId = "00000000-0000-0000-0000-000000000000", ResourceGroup = "test-rg", Location = "eastus",
                EnvironmentName = "test-env", AcrLoginServer = acr, AcrIdentityResourceId = acrIdentity
            });
        }

        return config;
    }

    /// <summary>A fake Azure with one app (or none), whose system identity is <see cref="Principal"/> once it has one.</summary>
    private sealed class Azure
    {
        public FakeProcessRunner Runner { get; }

        public List<JsonObject> Deployed { get; } = [];

        public bool Exists { get; set; }

        public string? Principal { get; set; }

        public bool Rbac { get; set; } = true;

        public List<string> Policies { get; } = [];

        public HashSet<string> Roles { get; } = [];

        public int FailDeploys { get; set; }

        public bool RefuseGrants { get; set; }

        public Azure()
        {
            Runner = new FakeProcessRunner()
                .When(Has("containerapp", "list"), _ => Ok(Exists ? $"[{App()}]" : "[]"))
                .When(s => s.Args.Count > 1 && s.Args[0] == "containerapp" && s.Args[1] == "show",
                    _ => Exists ? Ok(App()) : NotFound())
                .When(s => s.Args.Contains("identity.principalId"),
                    _ => Exists ? Ok(Principal ?? "") : NotFound())
                .When(s => s.Args.Contains("identity") && s.Args.Contains("assign"), _ =>
                {
                    Principal = "new-principal";
                    return Ok("");
                })
                .When(["acr", "show"], Ok(RegistryId))
                .When(Has("keyvault", "show"), _ => Ok(new JsonObject
                {
                    ["id"] = VaultId, ["rbac"] = Rbac, ["policies"] = new JsonArray([.. Policies.Select(p => (JsonNode)p)])
                }.ToJsonString()))
                .When(Has("role", "assignment", "list"), s => Ok(Roles.Contains(Role(s)) ? "1" : "0"))
                .When(Has("role", "assignment", "create"), s =>
                {
                    if (RefuseGrants)
                    {
                        return new ProcessResult(1, "", "(AuthorizationFailed) The client does not have authorization to perform action 'Microsoft.Authorization/roleAssignments/write'.");
                    }

                    Roles.Add(Role(s));
                    return Ok("");
                })
                .When(Has("keyvault", "set-policy"), s =>
                {
                    Policies.Add(s.Args[s.Args.ToList().IndexOf("--object-id") + 1]);
                    return Ok("");
                })
                .When(s => s.Args.Contains("--yaml"), s =>
                {
                    var path = s.Args[s.Args.ToList().IndexOf("--yaml") + 1];
                    var spec = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                    Deployed.Add(spec);
                    if (FailDeploys > 0 && !IsPlaceholder(spec))
                    {
                        FailDeploys--;
                        return new ProcessResult(1, "", "Failed to provision revision: unable to pull image using managed identity");
                    }

                    if (!Exists)
                    {
                        Exists = true;
                        Principal ??= "new-principal";
                    }

                    return Ok(App());
                });
        }

        private static string Role(ProcessSpec s)
        {
            var args = s.Args.ToList();
            return $"{args[args.IndexOf("--assignee-object-id") + 1]}|{args[args.IndexOf("--role") + 1]}|{args[args.IndexOf("--scope") + 1]}";
        }

        private static ProcessResult Ok(string output) => new(0, output, "");

        private static ProcessResult NotFound() => new(3, "", "(ResourceNotFound) The Resource 'Microsoft.App/containerApps/api' was not found.");

        private static string App() => new JsonObject
        {
            ["name"] = "api", ["id"] = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/api",
            ["properties"] = new JsonObject { ["latestRevisionName"] = "api--v1", ["configuration"] = new JsonObject() }
        }.ToJsonString();
    }

    /// <summary>Matches a call whose arguments hold <paramref name="sequence"/> in a row.</summary>
    private static Func<ProcessSpec, bool> Has(params string[] sequence)
        => s => Enumerable.Range(0, Math.Max(0, s.Args.Count - sequence.Length + 1))
            .Any(i => sequence.Select((a, j) => s.Args[i + j] == a).All(x => x));

    private static bool IsPlaceholder(JsonObject spec)
        => spec["properties"]!["template"]!["containers"]![0]!["image"]!.GetValue<string>() == AcaDeploymentTarget.PlaceholderImage;

    private static async Task<(AcaDeploymentTarget Target, List<TimeSpan> Waits, IReadOnlyList<DeploymentResult> Results)> ApplyAsync(
        Azure azure, EnvironmentConfig config, AcaFixtures.TempDir dir)
    {
        var waits = new List<TimeSpan>();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance)
        {
            Runner = azure.Runner, KeyVaultClientFactory = _ => new FakeKeyVault(), GrantDelay = (d, _) => { waits.Add(d); return Task.CompletedTask; }
        };
        await target.GenerateAsync(Manifest(), config, dir.Path, Ct);
        var results = await target.ApplyAsync(Manifest(), config, dir.Path, Ct);
        return (target, waits, results);
    }

    [Fact]
    public async Task NewApp_IsCreatedWithAPlaceholder_ThenGivenAccess_ThenDeployed()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();

        var (_, _, results) = await ApplyAsync(azure, Config(), dir);

        results.ShouldAllBe(r => r.Success);
        azure.Deployed.Count.ShouldBe(2);
        var placeholder = azure.Deployed[0];
        IsPlaceholder(placeholder).ShouldBeTrue();
        ((string)placeholder["identity"]!["type"]!).ShouldBe("SystemAssigned");
        placeholder["properties"]!["configuration"]!.AsObject().ContainsKey("secrets").ShouldBeFalse();
        placeholder["properties"]!["configuration"]!.AsObject().ContainsKey("ingress").ShouldBeFalse();
        placeholder["properties"]!["template"]!["containers"]![0]!.AsObject().ContainsKey("env").ShouldBeFalse();

        azure.Roles.ShouldBe([$"new-principal|Key Vault Secrets User|{VaultId}"]);
        var calls = azure.Runner.Calls.Select(c => string.Join(' ', c.Args)).ToList();
        calls.FindIndex(c => c.Contains("role assignment create"))
            .ShouldBeLessThan(calls.FindLastIndex(c => c.Contains("--yaml")));
        IsPlaceholder(azure.Deployed[1]).ShouldBeFalse();
        azure.Deployed[1]["properties"]!["configuration"]!["secrets"]!.AsArray().ShouldNotBeEmpty();
    }

    [Fact]
    public async Task Registry_GetsAcrPull_ForTheSystemIdentity()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();

        var (_, _, results) = await ApplyAsync(azure, Config(acr: "shopacr.azurecr.io", vaultIdentity: "/subscriptions/s/uai/apps"), dir);

        results.ShouldAllBe(r => r.Success);
        azure.Runner.Calls.ShouldContain(c => c.Args.Contains("acr") && c.Args.Contains("shopacr"));
        azure.Roles.ShouldBe([$"new-principal|AcrPull|{RegistryId}"]);
        ((string)azure.Deployed[0]["identity"]!["type"]!).ShouldBe("SystemAssigned,UserAssigned");
    }

    [Fact]
    public async Task ExistingAppWithAccess_IsDeployedOnce_WithoutGrants()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure { Exists = true, Principal = "p1" };
        azure.Roles.Add($"p1|Key Vault Secrets User|{VaultId}");

        var (_, waits, results) = await ApplyAsync(azure, Config(), dir);

        results.ShouldAllBe(r => r.Success);
        IsPlaceholder(azure.Deployed.ShouldHaveSingleItem()).ShouldBeFalse();
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("create") && c.Args.Contains("assignment"));
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("assign"));
        waits.ShouldBeEmpty();
    }

    [Fact]
    public async Task ExistingAppWithoutAnIdentity_IsGivenOne()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure { Exists = true };

        var (_, _, results) = await ApplyAsync(azure, Config(), dir);

        results.ShouldAllBe(r => r.Success);
        azure.Runner.Calls.ShouldContain(c => c.Args.Contains("identity") && c.Args.Contains("assign") && c.Args.Contains("--system-assigned"));
        azure.Roles.ShouldBe([$"new-principal|Key Vault Secrets User|{VaultId}"]);
        IsPlaceholder(azure.Deployed.ShouldHaveSingleItem()).ShouldBeFalse();
    }

    [Fact]
    public async Task AccessPolicyVault_GetsAPolicyToReadSecrets_Once()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure { Exists = true, Principal = "p1", Rbac = false };

        await ApplyAsync(azure, Config(), dir);
        await ApplyAsync(azure, Config(), dir);

        var policy = azure.Runner.Calls.Where(c => c.Args.Contains("set-policy")).ShouldHaveSingleItem();
        policy.Args.ShouldContain("p1");
        policy.Args.ShouldContain("get");
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("role") && c.Args.Contains("create"));
    }

    [Fact]
    public async Task JustGranted_DeployIsTriedAgain_WhileAccessTakesEffect()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure { FailDeploys = 2 };

        var (_, waits, results) = await ApplyAsync(azure, Config(), dir);

        results.ShouldAllBe(r => r.Success);
        waits.ShouldBe(AcaDeploymentTarget.GrantRetryDelays.Take(2));
    }

    [Fact]
    public async Task GrantRefused_Warns_AndDeploysOnce()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure { Exists = true, Principal = "p1", RefuseGrants = true, FailDeploys = 1 };

        var (_, waits, results) = await ApplyAsync(azure, Config(), dir);

        results.Single().Success.ShouldBeFalse();
        waits.ShouldBeEmpty();
        azure.Deployed.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UserAssignedIdentities_NeedNoBootstrap()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();

        await ApplyAsync(azure, Config(acr: "shopacr.azurecr.io", acrIdentity: "/subscriptions/s/uai/pull", vaultIdentity: "/subscriptions/s/uai/apps"), dir);

        IsPlaceholder(azure.Deployed.ShouldHaveSingleItem()).ShouldBeFalse();
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("identity.principalId") || c.Args.Contains("role"));
    }

    [Fact]
    public async Task JobPlaceholder_KeepsTheJobsTrigger_AndDropsSecretsAndRegistry()
    {
        using var dir = new AcaFixtures.TempDir();
        var spec = Path.Combine(dir.Path, "migrate.containerappjob.json");
        await File.WriteAllTextAsync(spec, """
            {"location":"eastus","name":"migrate","type":"Microsoft.App/jobs","identity":{"type":"SystemAssigned"},
             "properties":{"environmentId":"/env","configuration":{"triggerType":"Manual","replicaTimeout":600,"replicaRetryLimit":0,
               "manualTriggerConfig":{"parallelism":1,"replicaCompletionCount":1},
               "secrets":[{"name":"db","keyVaultUrl":"https://shop-kv.vault.azure.net/secrets/x","identity":"system"}],
               "registries":[{"server":"shopacr.azurecr.io","identity":"system"}]},
             "template":{"containers":[{"name":"migrate","image":"shopacr.azurecr.io/migrate:1","env":[{"name":"DB","secretRef":"db"}]}]}}}
            """, Ct);

        var path = await AcaDeploymentTarget.WritePlaceholderSpecAsync(spec, "migrate", job: true, Ct);
        try
        {
            var placeholder = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!;
            ((string)placeholder["type"]!).ShouldBe("Microsoft.App/jobs");
            ((string)placeholder["identity"]!["type"]!).ShouldBe("SystemAssigned");
            ((string)placeholder["properties"]!["environmentId"]!).ShouldBe("/env");
            var configuration = placeholder["properties"]!["configuration"]!.AsObject();
            ((string)configuration["triggerType"]!).ShouldBe("Manual");
            configuration.ContainsKey("secrets").ShouldBeFalse();
            configuration.ContainsKey("registries").ShouldBeFalse();
            var container = placeholder["properties"]!["template"]!["containers"]![0]!;
            ((string)container["name"]!).ShouldBe("migrate");
            ((string)container["image"]!).ShouldBe(AcaDeploymentTarget.PlaceholderImage);
            container.AsObject().ContainsKey("env").ShouldBeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
