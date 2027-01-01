using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>The Container Apps environment in a virtual network: the AppHost's, or one named in the config.</summary>
public sealed partial class AcaAzureResourceTests
{
    /// <summary>As Aspire 17 writes it for <c>AddAzureContainerAppEnvironment("aca").WithDelegatedSubnet(vnet.AddSubnet("apps", …))</c>.</summary>
    private const string Network = """
        "nat": { "type": "azure.bicep.v0", "path": "nat.module.bicep" },
        "vnet": { "type": "azure.bicep.v0", "path": "vnet.module.bicep", "params": { "nat_outputs_id": "{nat.outputs.id}" } },
        "aca-acr": { "type": "azure.bicep.v0", "path": "aca-acr.module.bicep" },
        "aca": { "type": "azure.bicep.v0", "path": "aca.module.bicep", "params": {
          "aca_acr_outputs_name": "{aca-acr.outputs.name}", "vnet_outputs_apps_id": "{vnet.outputs.apps_Id}", "userPrincipalId": "" } },
        "api": { "type": "project.v1", "path": "../Api/Api.csproj",
          "deployment": { "type": "azure.bicep.v0", "path": "api-containerapp.module.bicep", "params": {
            "aca_outputs_azure_container_apps_environment_id": "{aca.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_ID}" } } }
        """;

    /// <summary>What <c>WithInternalLoadBalancer(vnet)</c> adds.</summary>
    private const string PrivateDns = """
        "aca-private-dns": { "type": "azure.bicep.v0", "path": "aca-private-dns.module.bicep", "params": {
          "domain": "{aca.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN}", "ip": "{aca.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_STATIC_IP}",
          "vnet_outputs_id": "{vnet.outputs.id}" } },
        """;

    private const string AppsSubnet = "/subscriptions/sub/resourceGroups/test-rg/providers/Microsoft.Network/virtualNetworks/vnet-x1/subnets/apps";

    private AspireManifest InNetwork(bool isInternal = false)
    {
        Manifest(Network + "," + PrivateDns.Trim().TrimEnd(','));
        File.WriteAllText(Path.Combine(_dir.Path, "aca.module.bicep"), $$"""
            param vnet_outputs_apps_id string
            resource aca 'Microsoft.App/managedEnvironments@2025-07-01' = {
              properties: {
                vnetConfiguration: {
                  infrastructureSubnetId: vnet_outputs_apps_id
                  {{(isInternal ? "internal: true" : "")}}
                }
              }
            }
            """);
        return JsonSerializer.Deserialize<AspireManifest>($$"""{ "resources": { {{(isInternal ? PrivateDns : "")}} {{Network}} } }""")!
            .WithAzureModules(_dir.Path).WithInferredReferences();
    }

    [Fact]
    public async Task TheAppHostsNetworkComesFirst_AndTheEnvironmentIsCreatedInIt()
    {
        var azure = new Azure();

        await ProvisionAsync(azure, InNetwork());

        azure.Steps.ShouldBe(["nat", "vnet", "env"], "Aspire's own environment and its registry aren't made");
        var create = azure.Runner.Calls.Single(c => c.Args is ["containerapp", "env", "create", ..]);
        Azure.After(create, "--name").ShouldBe("test-env");
        Azure.After(create, "--infrastructure-subnet-resource-id").ShouldBe(AppsSubnet);
        Azure.After(create, "--internal-only").ShouldBe("false");
    }

    [Fact]
    public async Task AnInternalEnvironment_GetsItsDnsZone_OnceItExists()
    {
        var azure = new Azure();

        await ProvisionAsync(azure, InNetwork(isInternal: true));

        azure.Steps.ShouldBe(["nat", "vnet", "env", "aca-private-dns"]);
        azure.Environment!["properties"]!["vnetConfiguration"]!["internal"]!.GetValue<bool>().ShouldBeTrue();
        azure.Deployed[^1].Parameters.ToJsonString().ShouldBe(
            """{"domain":"calm-sea.westeurope.azurecontainerapps.io","ip":"10.0.0.9","vnet_outputs_id":"/ids/vnet"}""");

        azure.Steps.Clear();
        await ProvisionAsync(azure, InNetwork(isInternal: true));
        azure.Steps.ShouldBeEmpty();
        (await DiffAsync(azure, InNetwork(isInternal: true))).Where(d => d.Key != "api").ShouldAllBe(d => d.Value == DiffKind.Unchanged);
    }

    [Fact]
    public async Task ADriftCheck_WhichHasNoBicepFiles_SeesTheSame()
    {
        var azure = new Azure();
        var manifest = InNetwork(isInternal: true);
        await ProvisionAsync(azure, manifest);

        var stored = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(manifest))!;

        var diff = await DiffAsync(azure, stored);
        diff.Keys.Order().ShouldBe(["aca-private-dns", "api", "nat", "vnet"]);
        diff.Where(d => d.Key != "api").ShouldAllBe(d => d.Value == DiffKind.Unchanged);
    }

    [Theory]
    [InlineData(null, false, "isn't in the virtual network")]
    [InlineData("/subscriptions/sub/resourceGroups/other/providers/Microsoft.Network/virtualNetworks/v/subnets/s", true, "isn't in the virtual network")]
    [InlineData(AppsSubnet, false, "can be reached from the internet")]
    public async Task AnExistingEnvironmentElsewhere_StopsPlanAndApply_BeforeAnythingIsCreated(string? subnet, bool isInternal, string expected)
    {
        var azure = new Azure { Environment = Azure.Env(subnet, isInternal) };
        var manifest = InNetwork(isInternal: true);

        var apply = await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, manifest));
        var plan = await Should.ThrowAsync<InvalidOperationException>(() => Target(azure).PlanAsync(manifest, Config(), Output, Ct));

        apply.Message.ShouldContain(expected);
        apply.Message.ShouldContain("'aca' to ignoreResources");
        plan.Message.ShouldBe(apply.Message);
        azure.Steps.ShouldBeEmpty();
    }

    [Fact]
    public async Task IgnoringTheAppHostsEnvironment_KeepsTheExistingOne()
    {
        var azure = new Azure { Environment = Azure.Env(null) };
        var config = Config();
        config.IgnoreResources.Add("aca");

        await ProvisionAsync(azure, InNetwork(isInternal: true), config);

        azure.Steps.ShouldNotContain("env");
        azure.Steps.ShouldNotContain("aca-private-dns");
    }

    [Fact]
    public async Task APullRequestsNetwork_IsNotTheBasesEnvironments()
    {
        var azure = new Azure();
        await ProvisionAsync(azure, InNetwork());
        azure.Steps.Clear();

        (await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, InNetwork(), PullRequest()))).Message
            .ShouldContain("aca.environmentName");

        azure.Steps.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "internalEnvironment": true """)]
    public async Task ASubnetInTheConfig_IsUsedForANewEnvironment(string extra)
    {
        var azure = new Azure();
        azure.Runner.When(["workspace", "show"], new ProcessResult(0, "ws\n", "")).When(["workspace", "get-shared-keys"], new ProcessResult(0, "key\n", ""))
            .When(["containerapp", "create"], new ProcessResult(0, """{"id":"/x"}""", ""));
        var config = Config($$""", "subnetId": "{{AppsSubnet}}" {{extra}} """);
        var target = Target(azure);
        var manifest = AcaFixtures.SingleService();
        await target.GenerateAsync(manifest, config, Output, Ct);

        (await target.ApplyAsync(manifest, config, Output, Ct)).ShouldAllBe(r => r.Success);

        azure.Environment!["properties"]!["vnetConfiguration"]!.ToJsonString().ShouldBe(
            new JsonObject { ["infrastructureSubnetId"] = AppsSubnet, ["internal"] = extra.Length > 0 }.ToJsonString());
    }

    [Theory]
    [InlineData(""", "subnetId": "apps" """, "isn't the resource ID of a subnet")]
    [InlineData(""", "internalEnvironment": true """, "needs a virtual network")]
    public async Task SettingsThatCantWork_StopPlan(string extra, string expected)
        => (await Should.ThrowAsync<InvalidOperationException>(() => Target(new Azure()).PlanAsync(AcaFixtures.SingleService(), Config(extra), Output, Ct)))
            .Message.ShouldContain(expected);

    [Theory]
    [InlineData(true, "[]", true)]
    [InlineData(false, "[]", false)]
    [InlineData(true, """[{"name":"someone-elses","properties":{"environmentId":"/x/managedEnvironments/test-env"}}]""", false)]
    public async Task DestroyingTheNetworksGroup_RemovesTheEnvironmentInItFirst_WhenNothingElseUsesIt(bool managed, string apps, bool removed)
    {
        var azure = new Azure
        {
            Environment = Azure.Env(AppsSubnet.Replace("test-rg", "test-rg-pr-42", StringComparison.Ordinal), managed: managed)
        };
        azure.Tags["test-rg-pr-42"] = "deployify-env=pr-42";
        azure.Runner.When(["containerapp", "list"], new ProcessResult(0, apps, ""));
        var destroy = () => Target(azure).DestroyEnvironmentAsync(PullRequest(), new DeleteOptions { RemoveVolumes = true }, Ct);

        if (removed)
        {
            (await destroy()).Count.ShouldBe(2);
        }
        else
        {
            (await Should.ThrowAsync<InvalidOperationException>(destroy)).Message.ShouldContain("Delete it yourself");
        }

        azure.Runner.Calls.Where(c => c.Args.Contains("delete")).Select(c => string.Join(' ', c.Args.TakeWhile(a => a != "--name")))
            .ShouldBe(removed ? ["containerapp env delete", "group delete"] : []);
    }
}
