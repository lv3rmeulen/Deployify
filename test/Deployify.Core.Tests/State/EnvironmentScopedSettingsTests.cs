using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Services;
using Deployify.Core.State;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.State;

/// <summary>
/// An environment created by extending another gets a Kubernetes namespace prefix and a Nomad job prefix of its own, so
/// PR environments don't deploy over each other or over their base, and destroying one can't
/// delete another's namespaces or jobs.
/// </summary>
public sealed class EnvironmentScopedSettingsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDir _dir = new();
    private readonly StateManager _sut = new();

    public void Dispose() => _dir.Dispose();

    private string StatePath => Path.Combine(_dir.Path, "deployify-state.json");

    private const string Layered = """
        {
          "activeEnvironment": "staging",
          "environments": {
            "preview": {
              "abstract": true,
              "target": "Kubernetes",
              "imageTag": "latest",
              "targetConfig": {
                "kubernetes": { "context": "dev", "namespacePrefix": "shop", "ingressBaseDomain": "example.com" }
              }
            },
            "staging": { "extends": "preview", "imageTag": "staging" }
          }
        }
        """;

    [Theory]
    [InlineData("pr-42", "preview", "pr-42-preview")]
    [InlineData("PR_42", "shop", "pr-42-shop")]
    [InlineData("qa", "deployify", "qa-deployify")]
    [InlineData("prod-eu", "prod", "eu-prod")]
    [InlineData("shop", "shop", "shopshop")]
    [InlineData("--", "shop", "env-shop")]
    public void NamespacePrefix_PutsTheEnvironmentFirst(string environment, string basePrefix, string expected)
        => EnvironmentScopedSettings.NamespacePrefix(environment, basePrefix).ShouldBe(expected);

    [Theory]
    [InlineData("prod")]
    [InlineData("a-b")]
    [InlineData("x-x")]
    [InlineData("env")]
    public void NamespacePrefix_NeverFallsUnderTheBasePrefix(string basePrefix)
    {
        string[] names = ["a", "x", "prod", "prod-eu", "a-b", "a-b-c", "x-x", "x-x-x", "env", "env-env", "pr-1", "PR 7"];
        foreach (var name in names)
        {
            var prefix = EnvironmentScopedSettings.NamespacePrefix(name, basePrefix);
            // The targets own every labelled namespace starting with "{prefix}-": neither the base nor
            // the new environment may own the other's.
            $"{prefix}-api".StartsWith(basePrefix + "-", StringComparison.Ordinal).ShouldBeFalse($"{name} → {prefix}");
            $"{basePrefix}-api".StartsWith(prefix + "-", StringComparison.Ordinal).ShouldBeFalse($"{name} → {prefix}");
            EnvironmentScopedSettings.NamespaceLabel(prefix).ShouldBe(prefix);
        }
    }

    [Fact]
    public void Scope_KeepsTheKeyAsTheBaseSpellsIt()
    {
        var env = JsonNode.Parse("""{ "TargetConfig": { "Kubernetes": { "NamespacePrefix": "shop", "Context": "dev" } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(env, "pr-1");
        var kubernetes = env["TargetConfig"]!["Kubernetes"]!.AsObject();
        ((string)kubernetes["NamespacePrefix"]!).ShouldBe("pr-1-shop");
        ((string)kubernetes["IngressHostSuffix"]!).ShouldBe("-pr-1");
        kubernetes.Count.ShouldBe(3);
    }

    [Fact]
    public void Scope_PutsTheEnvironmentBeforeTheBasesHostSuffix()
    {
        var env = JsonNode.Parse("""{ "TargetConfig": { "kubernetes": { "namespacePrefix": "shop", "ingressHostSuffix": "-eu" } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(env, "PR_7");
        ((string)env["TargetConfig"]!["kubernetes"]!["ingressHostSuffix"]!).ShouldBe("-pr-7-eu");
    }

    [Fact]
    public void Scope_GivesAnExplicitSecretPrefix_TheEnvironmentsName_AndLeavesDefaultsAlone()
    {
        // With the base's prefix, every PR environment would write the base's Key Vault secrets.
        var env = JsonNode.Parse("""
            { "Secrets": { "keyVault": { "vaultName": "kv", "secretPrefix": "shop" }, "gcpSecretManager": { "secretPrefix": "shop-gcp" } } }
            """)!.AsObject();
        EnvironmentScopedSettings.Scope(env, "pr-42");
        ((string)env["Secrets"]!["keyVault"]!["secretPrefix"]!).ShouldBe("pr-42-shop");
        ((string)env["Secrets"]!["gcpSecretManager"]!["secretPrefix"]!).ShouldBe("pr-42-shop-gcp");

        var defaults = JsonNode.Parse("""{ "Secrets": { "keyVault": { "vaultName": "kv" } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(defaults, "pr-42");
        defaults["Secrets"]!["keyVault"]!.AsObject().ContainsKey("secretPrefix").ShouldBeFalse();
    }

    [Fact]
    public void Scope_StartsFromTheDefaultPrefixWhenTheBaseHasNone()
    {
        var env = JsonNode.Parse("""{ "TargetConfig": { "kubernetes": { "context": "dev" } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(env, "pr-1");
        ((string)env["TargetConfig"]!["kubernetes"]!["NamespacePrefix"]!).ShouldBe("pr-1-deployify");
    }

    [Fact]
    public void Scope_LeavesAnEnvironmentOnAnotherTargetAlone()
    {
        const string json = """{"Target":"Compose","TargetConfig":{"compose":{"projectName":"shop"}}}""";
        var env = JsonNode.Parse(json)!.AsObject();
        EnvironmentScopedSettings.Scope(env, "pr-1");
        env.ToJsonString().ShouldBe(json);
    }

    [Theory]
    [InlineData("""{"TargetConfig":{"aca":{"resourceGroup":"shop-rg"}}}""", """{"TargetConfig":{"aca":{"resourceGroup":"shop-rg","appPrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"aca":{"ResourceGroup":"shop-rg"}}}""", """{"TargetConfig":{"aca":{"ResourceGroup":"shop-rg","AppPrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"aca":{"azureResourceGroup":"shop-data"}}}""", """{"TargetConfig":{"aca":{"azureResourceGroup":"shop-data-pr-42","appPrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"aca":{"appPrefix":"shop"}}}""", """{"TargetConfig":{"aca":{"appPrefix":"pr-42-shop"}}}""")]
    [InlineData("""{"Target":"AzureContainerApps"}""", """{"Target":"AzureContainerApps","TargetConfig":{"aca":{"AppPrefix":"pr-42"}}}""")]
    public void Scope_GivesContainerApps_APrefixOfTheirOwn(string inherited, string expected)
    {
        // Apps are named after their service in the base's resource group: without a prefix, a PR
        // environment replaces the base's apps.
        var env = JsonNode.Parse(inherited)!.AsObject();
        EnvironmentScopedSettings.Scope(env, "PR_42");
        env.ToJsonString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("""{"TargetConfig":{"cloudrun":{"projectId":"shop"}}}""", """{"TargetConfig":{"cloudrun":{"projectId":"shop","servicePrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"cloudrun":{"ProjectId":"shop"}}}""", """{"TargetConfig":{"cloudrun":{"ProjectId":"shop","ServicePrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"cloudrun":{"servicePrefix":"shop"}}}""", """{"TargetConfig":{"cloudrun":{"servicePrefix":"pr-42-shop"}}}""")]
    [InlineData("""{"Target":"CloudRun"}""", """{"Target":"CloudRun","TargetConfig":{"cloudrun":{"ServicePrefix":"pr-42"}}}""")]
    public void Scope_GivesCloudRun_APrefixOfItsOwn(string inherited, string expected)
    {
        // Services are named after their Aspire service in the base's project and region: without a prefix, a PR
        // environment replaces the base's services, and destroying it deletes them.
        var env = JsonNode.Parse(inherited)!.AsObject();
        EnvironmentScopedSettings.Scope(env, "PR_42");
        env.ToJsonString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("""{"TargetConfig":{"nomad":{"namespace":"apps"}}}""", """{"TargetConfig":{"nomad":{"namespace":"apps","jobPrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"nomad":{"Namespace":"apps"}}}""", """{"TargetConfig":{"nomad":{"Namespace":"apps","JobPrefix":"pr-42"}}}""")]
    [InlineData("""{"TargetConfig":{"nomad":{"jobPrefix":"shop"}}}""", """{"TargetConfig":{"nomad":{"jobPrefix":"pr-42-shop"}}}""")]
    [InlineData("""{"TargetConfig":{"nomadconsul":{"datacenters":["dc1"]}}}""", """{"TargetConfig":{"nomadconsul":{"datacenters":["dc1"],"jobPrefix":"pr-42"}}}""")]
    [InlineData("""{"Target":"Nomad"}""", """{"Target":"Nomad","TargetConfig":{"nomad":{"JobPrefix":"pr-42"}}}""")]
    [InlineData("""{"Target":"NomadConsul","TargetConfig":{}}""", """{"Target":"NomadConsul","TargetConfig":{"nomadconsul":{"JobPrefix":"pr-42"}}}""")]
    public void Scope_GivesNomadJobs_APrefixOfTheirOwn(string inherited, string expected)
    {
        // Jobs are named after their service: without a prefix, a PR environment replaces the base's
        // jobs, and destroying it purges them.
        var env = JsonNode.Parse(inherited)!.AsObject();
        EnvironmentScopedSettings.Scope(env, "PR_42");
        env.ToJsonString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("clusters/prod", "clusters/prod-pr-42")]
    [InlineData(" deployify/prod/ ", "deployify/prod-pr-42")]
    [InlineData("clusters\\prod", "clusters/prod-pr-42")]
    public void Scope_GivesAnExplicitGitOpsPath_AFolderOfItsOwn(string basePath, string expected)
    {
        // With the base's folder, the PR environment's services would replace the base's, which the base's
        // Applications or Kustomizations deploy.
        var env = JsonNode.Parse($$"""{ "TargetConfig": { "gitops": { "repoUrl": "https://git.example.com/c.git", "path": {{JsonSerializer.Serialize(basePath)}} } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(env, "PR_42");
        ((string)env["TargetConfig"]!["gitops"]!["path"]!).ShouldBe(expected);
    }

    [Fact]
    public void Scope_GivesDigitalOcean_AnAppAndClustersOfItsOwn()
    {
        var env = JsonNode.Parse(
            """
            { "target": "digitalocean", "targetConfig": { "digitalocean": {
                "appName": "shop-prod", "region": "ams",
                "databases": { "pg": { "mode": "Cluster", "clusterName": "shop-pg" }, "cache": { "size": "db-s-1vcpu-2gb" } } } } }
            """)!.AsObject();

        EnvironmentScopedSettings.Scope(env, "PR_42");

        var section = env["targetConfig"]!["digitalocean"]!;
        section["appName"]!.GetValue<string>().ShouldBe("shop-prod-pr-42");
        section["region"]!.GetValue<string>().ShouldBe("ams");
        section["databases"]!["pg"]!["clusterName"]!.GetValue<string>().ShouldBe("shop-pg-pr-42");
        section["databases"]!["cache"]!.AsObject().ContainsKey("clusterName").ShouldBeFalse("the default follows the app's name");
    }

    [Fact]
    public void Scope_KeepsALongDigitalOceanAppName_ValidAndDifferentPerEnvironment()
    {
        static string AppName(string environment)
        {
            var env = JsonNode.Parse("""{ "TargetConfig": { "digitalocean": { "AppName": "contoso-storefront-prod" } } }""")!.AsObject();
            EnvironmentScopedSettings.Scope(env, environment);
            return env["TargetConfig"]!["digitalocean"]!["AppName"]!.GetValue<string>();
        }

        var names = new[] { AppName("feature-login-page"), AppName("feature-login-form") };

        names.Distinct().Count().ShouldBe(2);
        names.ShouldAllBe(n => n.Length <= 32 && n.StartsWith("contoso-storefront-prod", StringComparison.Ordinal));
    }

    [Fact]
    public void Scope_LeavesADigitalOceanSectionWithoutNamesAlone()
    {
        var env = JsonNode.Parse("""{ "targetConfig": { "digitalocean": { "region": "ams" } } }""")!.AsObject();

        EnvironmentScopedSettings.Scope(env, "pr-42");

        env.ToJsonString().ShouldBe("""{"targetConfig":{"digitalocean":{"region":"ams"}}}""");
    }

    [Fact]
    public void Scope_LeavesTheDefaultGitOpsPathAlone_SinceItFollowsTheEnvironmentsName()
    {
        var env = JsonNode.Parse("""{ "TargetConfig": { "gitops": { "repoUrl": "https://git.example.com/c.git" } } }""")!.AsObject();
        EnvironmentScopedSettings.Scope(env, "pr-42");
        env["TargetConfig"]!["gitops"]!.AsObject().ContainsKey("path").ShouldBeFalse();
    }

    [Fact]
    public async Task ANewExtendingEnvironment_OnArgoCd_SavesAGitOpsPathOfItsOwn()
    {
        await File.WriteAllTextAsync(StatePath, """
            {
              "environments": {
                "prod": {
                  "target": "ArgoCd",
                  "targetConfig": {
                    "kubernetes": { "namespacePrefix": "shop" },
                    "gitops": { "repoUrl": "https://git.example.com/c.git", "path": "deployify/prod" }
                  }
                }
              }
            }
            """, Ct);
        var file = await _sut.LoadFileAsync(_dir.Path, Ct);
        file.Environments["pr-42"] = StateManager.CreateExtending(file.Environments["prod"], "prod", "pr-42");
        await _sut.SaveFileAsync(file, _dir.Path, Ct);

        var reloaded = await _sut.LoadFileAsync(_dir.Path, Ct);
        var gitops = JsonNode.Parse(((JsonElement)reloaded.Environments["pr-42"].TargetConfig["gitops"]!).GetRawText())!;
        ((string)gitops["path"]!).ShouldBe("deployify/prod-pr-42");
        ((string)gitops["repoUrl"]!).ShouldBe("https://git.example.com/c.git");
        var prod = JsonNode.Parse(((JsonElement)reloaded.Environments["prod"].TargetConfig["gitops"]!).GetRawText())!;
        ((string)prod["path"]!).ShouldBe("deployify/prod");
    }

    [Fact]
    public async Task ANewExtendingEnvironment_HasItsOwnPrefix_AndSavesOnlyThat()
    {
        await File.WriteAllTextAsync(StatePath, Layered, Ct);
        var file = await _sut.LoadFileAsync(_dir.Path, Ct);
        file.Environments["pr-42"] = StateManager.CreateExtending(file.Environments["preview"], "preview", "pr-42");
        await _sut.SaveFileAsync(file, _dir.Path, Ct);

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(StatePath, Ct))!["Environments"]!["pr-42"]!.AsObject();
        saved.Select(p => p.Key).ShouldBe(["Extends", "TargetConfig"], ignoreOrder: true);
        var kubernetes = saved["TargetConfig"]!["kubernetes"]!.AsObject();
        kubernetes.Select(p => p.Key).ShouldBe(["namespacePrefix", "ingressHostSuffix"]);
        ((string)kubernetes["namespacePrefix"]!).ShouldBe("pr-42-shop");
        ((string)kubernetes["ingressHostSuffix"]!).ShouldBe("-pr-42");

        // Everything else still comes from the base.
        var reloaded = await _sut.LoadFileAsync(_dir.Path, Ct);
        var pr = Kubernetes(reloaded, "pr-42");
        ((string)pr["namespacePrefix"]!).ShouldBe("pr-42-shop");
        ((string)pr["context"]!).ShouldBe("dev");
        ((string)pr["ingressBaseDomain"]!).ShouldBe("example.com");
    }

    [Fact]
    public async Task AnExtendingEnvironmentAlreadyInTheFile_KeepsItsPrefix()
    {
        // It deployed to shop-* before: moving it would leave those namespaces behind.
        await File.WriteAllTextAsync(StatePath, Layered, Ct);
        var file = await _sut.LoadFileAsync(_dir.Path, Ct);
        ((string)Kubernetes(file, "staging")["namespacePrefix"]!).ShouldBe("shop");

        await _sut.SaveFileAsync(file, _dir.Path, Ct);
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(StatePath, Ct))!["Environments"]!["staging"]!.AsObject();
        saved.ContainsKey("TargetConfig").ShouldBeFalse();
    }

    private static JsonObject Kubernetes(Deployify.Core.Models.DeployifyStateFile file, string environment)
        => JsonNode.Parse(((JsonElement)file.Environments[environment].TargetConfig["kubernetes"]!).GetRawText())!.AsObject();
}
