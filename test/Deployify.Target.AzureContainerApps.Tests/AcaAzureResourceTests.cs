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
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>The Azure resources of an AppHost: their Bicep modules are deployed first, and the apps get what those give back.</summary>
public sealed partial class AcaAzureResourceTests : IDisposable
{
    private readonly AcaFixtures.TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    private string Output => Path.Combine(_dir.Path, "out");

    /// <summary>As Aspire 17 writes it for <c>AddAzureStorage("storage").AddBlobs("blobs")</c>, without an Azure environment.</summary>
    private const string Storage = """
        "storage": { "type": "azure.bicep.v0", "path": "storage.module.bicep" },
        "blobs": { "type": "value.v0", "connectionString": "{storage.outputs.blobEndpoint}" },
        "storage-roles": { "type": "azure.bicep.v0", "path": "storage-roles.module.bicep",
          "params": { "storage_outputs_name": "{storage.outputs.name}", "principalType": "", "principalId": "" } },
        "api": { "type": "project.v0", "path": "../Api/Api.csproj", "env": { "ConnectionStrings__blobs": "{blobs.connectionString}" },
          "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": true } } },
        "other": { "type": "project.v0", "path": "../Other/Other.csproj" }
        """;

    /// <summary>The same with <c>AddAzureContainerAppEnvironment("aca")</c>: an identity and roles for each app.</summary>
    private const string OwnIdentities = """
        "aca-acr": { "type": "azure.bicep.v0", "path": "aca-acr.module.bicep" },
        "aca": { "type": "azure.bicep.v0", "path": "aca.module.bicep", "params": { "aca_acr_outputs_name": "{aca-acr.outputs.name}", "userPrincipalId": "" } },
        "storage": { "type": "azure.bicep.v0", "path": "storage.module.bicep" },
        "blobs": { "type": "value.v0", "connectionString": "{storage.outputs.blobEndpoint}" },
        "api": { "type": "project.v1", "path": "../Api/Api.csproj",
          "deployment": { "type": "azure.bicep.v0", "path": "api-containerapp.module.bicep", "params": {
            "aca_outputs_azure_container_apps_environment_id": "{aca.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_ID}",
            "api_identity_outputs_id": "{api-identity.outputs.id}", "api_identity_outputs_clientid": "{api-identity.outputs.clientId}" } },
          "env": { "ConnectionStrings__blobs": "{blobs.connectionString}" } },
        "api-identity": { "type": "azure.bicep.v0", "path": "api-identity.module.bicep" },
        "api-roles-storage": { "type": "azure.bicep.v0", "path": "api-roles-storage.module.bicep",
          "params": { "storage_outputs_name": "{storage.outputs.name}", "principalId": "{api-identity.outputs.principalId}" } }
        """;

    /// <summary><c>AddAzurePostgresFlexibleServer("pg").WithPasswordAuthentication().AddDatabase("db")</c>.</summary>
    private const string Password = """
        "pg": { "type": "azure.bicep.v0", "path": "pg.module.bicep", "connectionString": "{pg-kv.secrets.connectionstrings--pg}",
          "params": { "administratorLoginPassword": "{pg-password.value}", "pg_kv_outputs_name": "{pg-kv.outputs.name}" } },
        "pg-kv": { "type": "azure.bicep.v0", "path": "pg-kv.module.bicep", "connectionString": "{pg-kv.outputs.vaultUri}" },
        "db": { "type": "value.v0", "connectionString": "{pg-kv.secrets.connectionstrings--db}" },
        "pg-kv-roles": { "type": "azure.bicep.v0", "path": "pg-kv-roles.module.bicep",
          "params": { "pg_kv_outputs_name": "{pg-kv.outputs.name}", "principalType": "", "principalId": "" } },
        "pg-password": { "type": "parameter.v0", "value": "{pg-password.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } },
        "api": { "type": "project.v0", "path": "../Api/Api.csproj",
          "env": { "ConnectionStrings__db": "{db.connectionString}", "DB_HOST": "{pg.outputs.hostName}" } }
        """;

    /// <summary>A fake Azure that remembers its deployments and resource groups.</summary>
    private sealed class Azure : ILogger<AcaDeploymentTarget>
    {
        public FakeProcessRunner Runner { get; }

        public Dictionary<string, List<JsonObject>> Groups { get; } = new(StringComparer.Ordinal) { ["test-rg"] = [] };

        public Dictionary<string, string> Tags { get; } = [];

        /// <summary>Each module deployed: its file without the extension, its group and its parameters.</summary>
        public List<(string Module, string Group, JsonObject Parameters)> Deployed { get; } = [];

        public Func<string, ProcessResult?> Fail { get; set; } = _ => null;

        public bool ListsOutputs { get; set; } = true;

        public bool Identity { get; set; }

        /// <summary>The Container Apps environment, as Azure shows it; null until it is created.</summary>
        public JsonObject? Environment { get; set; }

        /// <summary>What was done in order: modules, and the environment as "env".</summary>
        public List<string> Steps { get; } = [];

        public List<string> Logged { get; } = [];

        private readonly Lock _lock = new();

        public Azure()
        {
            Runner = new FakeProcessRunner()
                .When(s => s.Args is ["containerapp", "env", "show", ..], _ => Environment is null
                    ? new ProcessResult(3, "", "(ResourceNotFound) The environment was not found.") : new ProcessResult(0, Environment.ToJsonString(), ""))
                .When(s => s.Args is ["containerapp", "env", "create", ..], s =>
                {
                    Steps.Add("env");
                    Environment = Env(s.Args.Contains("--infrastructure-subnet-resource-id") ? After(s, "--infrastructure-subnet-resource-id") : null,
                        s.Args.Contains("--internal-only") && After(s, "--internal-only") == "true");
                    return new ProcessResult(0, "", "");
                })
                .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
                .When(s => s.Args is ["group", "exists", ..], s => new ProcessResult(0, Groups.ContainsKey(After(s, "--name")) ? "true" : "false", ""))
                .When(s => s.Args is ["group", "create", ..], s =>
                {
                    Groups[After(s, "--name")] = [];
                    Tags[After(s, "--name")] = string.Join(' ', s.Args);
                    return new ProcessResult(0, "", "");
                })
                .When(s => s.Args is ["group", "show", ..], s => Tags.TryGetValue(After(s, "--name"), out var tags)
                    ? new ProcessResult(0, tags.Contains("deployify-env=pr-42") ? """{"deployify-managed-by":"deployify","deployify-env":"pr-42"}""" : "{}", "")
                    : new ProcessResult(3, "", "(ResourceGroupNotFound) Resource group could not be found."))
                .When(s => s.Args is ["identity", "show", ..], _ => Identity ? IdentityResult() : new ProcessResult(3, "", "(ResourceNotFound) not found"))
                .When(s => s.Args is ["identity", "create", ..], _ =>
                {
                    Identity = true;
                    return IdentityResult();
                })
                .When(s => s.Args is ["deployment", "group", "list", ..], s => Groups.TryGetValue(After(s, "--resource-group"), out var all)
                    ? new ProcessResult(0, new JsonArray([.. all.Select(d => Listed(d, ListsOutputs))]).ToJsonString(), "")
                    : new ProcessResult(3, "", "(ResourceGroupNotFound) Resource group could not be found."))
                .When(s => s.Args is ["deployment", "group", "show", ..], s => new ProcessResult(0,
                    Listed(Groups[After(s, "--resource-group")].Single(d => d["name"]!.ToString() == After(s, "--name")), outputs: true).ToJsonString(), ""))
                .When(s => s.Args is ["deployment", "group", "create", ..], Deploy);
        }

        public static JsonObject Env(string? subnet, bool isInternal = false, bool managed = true) => new()
        {
            ["id"] = "/ids/test-env", ["location"] = "West Europe", ["tags"] = managed ? new JsonObject { ["deployify-managed-by"] = "deployify" } : null,
            ["properties"] = new JsonObject
            {
                ["defaultDomain"] = "calm-sea.westeurope.azurecontainerapps.io", ["staticIp"] = "10.0.0.9",
                ["vnetConfiguration"] = subnet is null ? null : new JsonObject { ["infrastructureSubnetId"] = subnet, ["internal"] = isInternal }
            }
        };

        private static JsonObject Listed(JsonObject deployment, bool outputs)
        {
            var copy = deployment.DeepClone().AsObject();
            if (!outputs)
            {
                copy["outputs"] = null;
            }

            return copy;
        }

        private static ProcessResult IdentityResult() => new(0,
            """{"id":"/ids/shared","clientId":"client-shared","principalId":"principal-shared","name":"deployify-prod-apps"}""", "");

        private ProcessResult Deploy(ProcessSpec s)
        {
            lock (_lock)
            {
                var module = Path.GetFileName(After(s, "--template-file")).Replace(".module.bicep", "");
                if (Fail(module) is { } failure)
                {
                    return failure;
                }

                var file = JsonNode.Parse(File.ReadAllText(After(s, "--parameters")[1..]))!["parameters"]!.AsObject();
                var parameters = new JsonObject(file.Select(p => KeyValuePair.Create(p.Key, p.Value!["value"]?.DeepClone())));
                Steps.Add(module);
                Deployed.Add((module, After(s, "--resource-group"), parameters));
                var outputs = new JsonObject
                {
                    ["name"] = Value($"{module}-x1"), ["blobEndpoint"] = Value($"https://{module}-x1.blob.core.windows.net/"),
                    ["vaultUri"] = Value($"https://{module}-x1.vault.azure.net/"), ["hostName"] = Value($"{module}-x1.postgres.database.azure.com"),
                    ["apps_Id"] = Value(Subnet(After(s, "--resource-group"))), ["id"] = Value($"/ids/{module}"), ["clientId"] = Value($"client-{module}"), ["principalId"] = Value($"principal-{module}")
                };
                var group = Groups[After(s, "--resource-group")];
                group.RemoveAll(d => d["name"]!.ToString() == After(s, "--name"));
                group.Add(new JsonObject
                {
                    ["name"] = After(s, "--name"), ["state"] = "Succeeded", ["time"] = $"2027-01-01T00:00:{Deployed.Count:00}", ["outputs"] = outputs
                });
                return new ProcessResult(0, new JsonObject
                {
                    ["properties"] = new JsonObject { ["provisioningState"] = "Succeeded", ["outputs"] = outputs.DeepClone() }
                }.ToJsonString(), "");
            }

            static string Subnet(string group) => $"/subscriptions/sub/resourceGroups/{group}/providers/Microsoft.Network/virtualNetworks/vnet-x1/subnets/apps";

            static JsonNode Value(string text) => new JsonObject { ["type"] = "String", ["value"] = text };
        }

        public static string After(ProcessSpec s, string option) => s.Args[s.Args.ToList().IndexOf(option) + 1];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Logged.Add(formatter(state, exception));
    }

    private AspireManifest Manifest(string resources, string bicep = "// a module")
    {
        var manifest = JsonSerializer.Deserialize<AspireManifest>($$"""{ "resources": { {{resources}} } }""")!;
        foreach (var path in manifest.Resources.Values.Where(r => ResourceTypes.IsAzureModule(r.Type)).Select(r => r.Path!))
        {
            File.WriteAllText(Path.Combine(_dir.Path, path), $"{bicep} {path}");
        }

        return manifest.WithAzureModules(_dir.Path).WithInferredReferences();
    }

    private static EnvironmentConfig Config(string extra = "", string name = "prod")
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = name;
        config.Parameters["pg-password"] = "s3cret-pass";
        config.TargetConfig["aca"] = JsonDocument.Parse($$"""
            { "subscriptionId": "sub", "resourceGroup": "test-rg", "environmentName": "test-env", "location": "westeurope" {{extra}} }
            """).RootElement;
        return config;
    }

    private static AcaDeploymentTarget Target(Azure azure) => new(Substitute.For<IPublisher>(), azure)
    {
        Runner = azure.Runner, ModuleRetryDelay = (_, _) => Task.CompletedTask
    };

    private async Task<List<string>> ProvisionAsync(Azure azure, AspireManifest manifest, EnvironmentConfig? config = null)
    {
        var progress = new List<string>();
        await Target(azure).ProvisionAsync(new InfrastructureRequest
        {
            Manifest = manifest, Config = config ?? Config(), OutputDirectory = Output, OnProgress = (r, m) => progress.Add($"{r}: {m}")
        }, Ct);
        return progress;
    }

    private async Task<Dictionary<string, DiffKind>> DiffAsync(Azure azure, AspireManifest manifest, EnvironmentConfig? config = null)
        => (await Target(azure).DiffAsync(manifest, config ?? Config(), Output, Ct)).ToDictionary(d => d.ServiceName, d => d.Kind);

    private JsonNode Spec(string service) => JsonNode.Parse(File.ReadAllText(Path.Combine(Output, $"{service}.containerapp.json")))!;

    private static Dictionary<string, string?> Env(JsonNode spec)
        => (spec["properties"]!["template"]!["containers"]![0]!["env"] as JsonArray ?? []).ToDictionary(e => e!["name"]!.ToString(), e => e!["value"]?.ToString());

    // ── apply ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ResourcesComeInOrder_AndTheAppsGetTheirAddressAndASharedIdentity()
    {
        var azure = new Azure();

        var progress = await ProvisionAsync(azure, Manifest(Storage));

        azure.Deployed.Select(d => d.Module).ShouldBe(["storage", "storage-roles"]);
        azure.Deployed.ShouldAllBe(d => d.Group == "test-rg");
        azure.Deployed[1].Parameters.ToJsonString().ShouldBe(
            """{"principalId":"principal-shared","principalType":"ServicePrincipal","storage_outputs_name":"storage-x1"}""");
        var api = Spec("api");
        Env(api)["ConnectionStrings__blobs"].ShouldBe("https://storage-x1.blob.core.windows.net/");
        Env(api)["AZURE_CLIENT_ID"].ShouldBe("client-shared");
        Env(api)["AZURE_TOKEN_CREDENTIALS"].ShouldBe("ManagedIdentityCredential");
        api["identity"]!["userAssignedIdentities"]!.AsObject().Select(i => i.Key).ShouldBe(["/ids/shared"]);
        progress.ShouldContain(p => p.StartsWith("storage: Azure resource ready"));

        Env(Spec("other")).ShouldNotContainKey("AZURE_CLIENT_ID", "it uses no Azure resource");
        Spec("other")["identity"].ShouldBeNull();
    }

    [Fact]
    public async Task WithAnAzureEnvironmentInTheAppHost_EachAppHasItsOwnIdentity_AndThatEnvironmentIsntMade()
    {
        var azure = new Azure();

        await ProvisionAsync(azure, Manifest(OwnIdentities));

        azure.Deployed.Select(d => d.Module).Order().ShouldBe(["api-identity", "api-roles-storage", "storage"]);
        azure.Deployed[^1].Parameters["principalId"]!.ToString().ShouldBe("principal-api-identity");
        Env(Spec("api"))["AZURE_CLIENT_ID"].ShouldBe("client-api-identity");
        Spec("api")["identity"]!["userAssignedIdentities"]!.AsObject().Select(i => i.Key).ShouldBe(["/ids/api-identity"]);
        azure.Identity.ShouldBeFalse("nothing needs a shared one");
    }

    [Fact]
    public async Task AKeyVaultSecret_IsReadByTheApp_AndNeverByDeployify()
    {
        var azure = new Azure();

        await ProvisionAsync(azure, Manifest(Password));

        azure.Deployed.Select(d => d.Module).First().ShouldBe("pg-kv");
        azure.Deployed.Single(d => d.Module == "pg").Parameters["administratorLoginPassword"]!.ToString().ShouldBe("s3cret-pass");
        var api = Spec("api");
        var secret = api["properties"]!["configuration"]!["secrets"]!.AsArray().ShouldHaveSingleItem()!;
        secret["keyVaultUrl"]!.ToString().ShouldBe("https://pg-kv-x1.vault.azure.net/secrets/connectionstrings--db");
        secret["identity"]!.ToString().ShouldBe("/ids/shared");
        secret["value"].ShouldBeNull();
        var variable = api["properties"]!["template"]!["containers"]![0]!["env"]!.AsArray().Single(e => e!["name"]!.ToString() == "ConnectionStrings__db")!;
        variable["secretRef"]!.ToString().ShouldBe(secret["name"]!.ToString());
        Env(api)["DB_HOST"].ShouldBe("pg-x1.postgres.database.azure.com");

        azure.Runner.Calls.ShouldNotContain(c => c.Args.Any(a => a.Contains("s3cret-pass")));
        azure.Logged.ShouldNotContain(l => l.Contains("s3cret-pass"));
        azure.Runner.Calls.Where(c => c.Args is ["deployment", ..]).ShouldAllBe(c => c.Sensitive);
        azure.Runner.Calls.Where(c => c.Args.Contains("--parameters")).ShouldAllBe(c => !File.Exists(Azure.After(c, "--parameters").Substring(1)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondApply_DeploysNothingAgain(bool listsOutputs)
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Password));
        azure.Deployed.Clear();
        azure.ListsOutputs = listsOutputs;
        File.Delete(Path.Combine(Output, "api.containerapp.json"));

        await ProvisionAsync(azure, Manifest(Password));

        azure.Deployed.ShouldBeEmpty();
        Env(Spec("api"))["DB_HOST"].ShouldBe("pg-x1.postgres.database.azure.com");
    }

    [Fact]
    public async Task AFailedResource_StopsTheApply_AndTheNextOneGoesOnFromThere()
    {
        var azure = new Azure { Fail = m => m == "storage-roles" ? new ProcessResult(1, "", "ERROR: AuthorizationFailed") : null };

        var message = (await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, Manifest(Storage)))).Message;
        message.ShouldContain("storage-roles: ERROR: AuthorizationFailed");
        message.ShouldContain("no service was");
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("--yaml"));

        azure.Deployed.Clear();
        azure.Fail = _ => null;
        await ProvisionAsync(azure, Manifest(Storage));
        azure.Deployed.ShouldHaveSingleItem().Module.ShouldBe("storage-roles");
    }

    [Fact]
    public async Task AnIdentityThatIsntKnownEverywhereYet_IsTriedAgain()
    {
        var left = 2;
        var azure = new Azure { Fail = m => m == "storage-roles" && left-- > 0 ? new ProcessResult(1, "", "PrincipalNotFound: does not exist in the directory") : null };

        await ProvisionAsync(azure, Manifest(Storage));

        azure.Deployed.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AnExistingResource_IsLookedUpInItsOwnResourceGroup()
    {
        var azure = new Azure();
        azure.Groups["other-rg"] = [];
        var manifest = Manifest(Storage.Replace("azure.bicep.v0", "azure.bicep.v1").Replace("""storage.module.bicep" }""", """storage.module.bicep", "scope": { "resourceGroup": "other-rg" } }"""));

        await ProvisionAsync(azure, manifest);

        azure.Deployed.ShouldContain(d => d.Module == "storage" && d.Group == "other-rg");
    }

    [Fact]
    public async Task ValuesGetTheTypeTheModuleWants()
    {
        var azure = new Azure();
        var manifest = Manifest("""
            "custom": { "type": "azure.bicep.v0", "path": "custom.bicep", "params": { "flag": "True", "count": "3", "text": "3", "names": ["a", "b"] } }
            """, "param flag bool\nparam count int = 1\nparam text string\nparam names array\n//");

        await ProvisionAsync(azure, manifest);

        azure.Deployed.ShouldHaveSingleItem().Parameters.ToJsonString().ShouldBe("""{"count":3,"flag":true,"names":["a","b"],"text":"3"}""");
    }

    [Fact]
    public async Task WithoutAzureResources_AzureIsntAskedForAny()
    {
        var azure = new Azure();

        await ProvisionAsync(azure, AcaFixtures.SimpleManifest());

        azure.Runner.Calls.ShouldBeEmpty();
    }

    // ── plan ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plan_ShowsWhatApplyWillDo_AndCreatesNothing()
    {
        var azure = new Azure();
        var plan = await Target(azure).PlanAsync(Manifest(Storage), Config(), Output, Ct);

        plan.ToCreate.ShouldBe(["storage", "storage-roles", "api", "other"]);
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("create"));

        await ProvisionAsync(azure, Manifest(Storage));
        (await DiffAsync(azure, Manifest(Storage)))["storage"].ShouldBe(DiffKind.Unchanged);
        (await DiffAsync(azure, Manifest(Storage)))["storage-roles"].ShouldBe(DiffKind.Unchanged);
    }

    [Fact]
    public async Task AChangedModule_ShowsAsChanged_AndTheAppsKeepItsAddressMeanwhile()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Storage));

        var changed = Manifest(Storage, "// another module");
        (await DiffAsync(azure, changed))["storage"].ShouldBe(DiffKind.Changed);
        await Target(azure).GenerateAsync(changed, Config(), Output, Ct);
        Env(Spec("api"))["ConnectionStrings__blobs"].ShouldBe("https://storage-x1.blob.core.windows.net/");
    }

    [Fact]
    public async Task AChangedPassword_ChangesTheDatabase_AndOnlyThat()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Password));
        var config = Config();
        config.Parameters["pg-password"] = "another";

        var diff = await DiffAsync(azure, Manifest(Password), config);

        diff["pg"].ShouldBe(DiffKind.Changed);
        diff["pg-kv"].ShouldBe(DiffKind.Unchanged);
        diff["pg-kv-roles"].ShouldBe(DiffKind.Unchanged);
    }

    [Fact]
    public async Task WhenAzureCantBeAsked_NothingShowsAsNew()
    {
        var azure = new Azure();
        azure.Runner.When(s => s.Args is ["deployment", "group", "list", ..], _ => new ProcessResult(1, "", "Please run 'az login'"));

        var diff = await DiffAsync(azure, Manifest(Storage));

        diff["storage"].ShouldBe(DiffKind.Unknown);
        await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, Manifest(Storage)));
        azure.Deployed.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIgnoredResource_TakesItsRolesWithIt()
    {
        var azure = new Azure();
        var config = Config();
        config.IgnoreResources.Add("storage");

        await ProvisionAsync(azure, Manifest(Storage), config);

        azure.Deployed.ShouldBeEmpty();
    }

    [Fact]
    public async Task AParameterWithoutAValue_StopsThePlan()
    {
        var manifest = Manifest("""
            "sku": { "type": "parameter.v0", "value": "{sku.inputs.value}", "inputs": { "value": { "type": "string" } } },
            "custom": { "type": "azure.bicep.v0", "path": "custom.bicep", "params": { "sku": "{sku.value}" } }
            """);

        (await Should.ThrowAsync<InvalidOperationException>(() => Target(new Azure()).PlanAsync(manifest, Config(), Output, Ct)))
            .Message.ShouldContain("'custom' needs {sku.inputs.value}");
    }

    [Fact]
    public async Task AMissingBicepFile_StopsThePlan()
    {
        var manifest = Manifest(Storage);
        manifest.Resources["storage"].ModuleFile = manifest.Resources["storage"].ModuleHash = null;

        (await Should.ThrowAsync<InvalidOperationException>(() => Target(new Azure()).PlanAsync(manifest, Config(), Output, Ct)))
            .Message.ShouldContain("storage.module.bicep");
    }

    /// <summary>A drift check compares with the manifest in the state, far from the Bicep files it was deployed from.</summary>
    [Fact]
    public async Task TheDeployedManifest_IsEnoughToCompareWith()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Storage));
        var stored = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(Manifest(Storage)))!;
        stored.Resources["storage"].ModuleFile.ShouldBeNull();

        await Target(azure).GenerateAsync(stored, Config(), Output, Ct);

        (await DiffAsync(azure, stored))["storage"].ShouldBe(DiffKind.Unchanged);
        (await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, stored))).Message.ShouldContain(".bicep");
    }

    // ── PR environments and destroy ──────────────────────────────────────────

    private static EnvironmentConfig PullRequest() => Config(""", "appPrefix": "pr-42" """, "pr-42");

    [Fact]
    public async Task APrEnvironment_GetsResourcesOfItsOwn()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Storage));
        azure.Deployed.Clear();

        await ProvisionAsync(azure, Manifest(Storage), PullRequest());

        azure.Deployed.Select(d => d.Group).Distinct().ShouldBe(["test-rg-pr-42"]);
        azure.Tags["test-rg-pr-42"].ShouldContain("--location westeurope --tags deployify-managed-by=deployify deployify-env=pr-42");
    }

    [Fact]
    public async Task Destroy_RemovesAPrEnvironmentsResources_OnlyWhenAsked()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, Manifest(Storage), PullRequest());
        IEnumerable<string> Deletes() => azure.Runner.Calls.Where(c => c.Args is ["group", "delete", ..]).Select(c => Azure.After(c, "--name"));

        (await Target(azure).DestroyEnvironmentAsync(PullRequest(), new DeleteOptions(), Ct)).ShouldBeEmpty();
        (await Target(azure).DescribeKeptAsync(PullRequest(), new DeleteOptions(), Ct)).ShouldContain(k => k.Contains("test-rg-pr-42") && k.Contains("--volumes"));
        Deletes().ShouldBeEmpty();

        (await Target(azure).DestroyEnvironmentAsync(PullRequest(), new DeleteOptions { RemoveVolumes = true }, Ct)).ShouldHaveSingleItem().ShouldContain("test-rg-pr-42");
        Deletes().ShouldBe(["test-rg-pr-42"]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "azureResourceGroup": "data-rg" """)]
    public async Task Destroy_NeverDeletesAGroupThatIsntThisEnvironmentsOwn(string extra)
    {
        var azure = new Azure();
        azure.Tags["test-rg"] = "deployify-env=pr-42";
        azure.Tags["data-rg"] = "made by hand";

        (await Target(azure).DestroyEnvironmentAsync(Config(extra, "pr-42"), new DeleteOptions { RemoveVolumes = true }, Ct)).ShouldBeEmpty();

        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
    }
}
