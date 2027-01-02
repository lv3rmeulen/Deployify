using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>How apps call one that only takes HTTPS: at its full address, which ends with the environment's domain.</summary>
public sealed partial class AcaAzureResourceTests
{
    private const string Domain = "calm-sea.westeurope.azurecontainerapps.io";

    /// <summary><c>web</c> calls <c>api</c>, as Aspire 17 writes it.</summary>
    private static AspireManifest Calls(bool external = true, string more = "")
    {
        var isExternal = external ? "true" : "false";
        return JsonSerializer.Deserialize<AspireManifest>($$"""
            { "resources": {
                "api": { "type": "project.v1", "path": "../Api/Api.csproj", "env": { "HTTP_PORTS": "{api.bindings.http.targetPort}" }, "bindings": {
                  "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "external": {{isExternal}} },
                  "https": { "scheme": "https", "protocol": "tcp", "transport": "http", "external": {{isExternal}} },
                  "management": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 9000 } } },
                "web": { "type": "project.v1", "path": "../Web/Web.csproj", "env": {
                  "services__api__http__0": "{api.bindings.http.url}", "services__api__https__0": "{api.bindings.https.url}",
                  "PARTS": "{api.bindings.http.scheme}://{api.bindings.http.host}:{api.bindings.http.port}", "MANAGEMENT": "{api.bindings.management.url}" } }{{more}} } }
            """)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APublicApp_IsCalledAtItsFullAddress_AlsoOnAFirstDeploy(bool exists)
    {
        var azure = new Azure { Environment = exists ? Azure.Env(null) : null };

        var progress = await ProvisionAsync(azure, Calls());

        var web = Env(Spec("web"));
        web["services__api__http__0"].ShouldBe($"https://api.{Domain}");
        web["services__api__https__0"].ShouldBe($"https://api.{Domain}");
        web["PARTS"].ShouldBe($"https://api.{Domain}:443");
        web["MANAGEMENT"].ShouldBe("http://api:9000", "an additional port isn't public, and has no certificate");
        Env(Spec("api"))["HTTP_PORTS"].ShouldBe("8080");
        azure.Steps.ShouldBe(exists ? [] : ["env"]);
        progress.Any(p => p.Contains("creating the Container Apps environment;")).ShouldBe(!exists);
    }

    [Theory]
    [InlineData("", "https://pr-42-api.")]
    [InlineData(""", "services": { "api": { "resource": { "properties": { "configuration": { "ingress": { "external": false } } } } } } """, "https://pr-42-api.internal.")]
    public async Task TheAddress_FollowsTheAppsNameAndIngress(string extra, string expected)
    {
        var azure = new Azure { Environment = Azure.Env(null) };

        await ProvisionAsync(azure, Calls(), Config(""", "appPrefix": "pr-42" """ + extra, "pr-42"));

        Env(Spec("web"))["services__api__http__0"].ShouldBe(expected + Domain);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, """, "ingressType": "Internal" """)]
    [InlineData(true, """, "services": { "api": { "resource": { "properties": { "configuration": { "ingress": { "allowInsecure": true } } } } } } """)]
    public async Task AnAppThatTakesHttp_IsCalledByName_WithoutAskingAzure(bool external, string extra)
    {
        var azure = new Azure();

        await ProvisionAsync(azure, Calls(external), Config(extra));
        await Target(azure).GenerateAsync(Calls(external), Config(extra), Output, Ct);

        Env(Spec("web"))["services__api__http__0"].ShouldBe("http://api");
        Env(Spec("web"))["PARTS"].ShouldBe("http://api:80");
        azure.Runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task APublicAppThatNobodyCalls_NeedsNothing()
    {
        var azure = new Azure();
        var manifest = Calls();
        manifest.Resources.Remove("web");

        await ProvisionAsync(azure, manifest);

        azure.Runner.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task BeforeTheEnvironmentExists_PlanLeavesTheAddressOpen()
    {
        var azure = new Azure();

        (await Target(azure).PlanAsync(Calls(), Config(), Output, Ct)).ToCreate.Count.ShouldBe(2);

        Env(Spec("web"))["services__api__http__0"].ShouldBe("{api.bindings.http.url}");
        azure.Steps.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAzureResourceThatNeedsTheAddress_ComesAfterTheEnvironment()
    {
        var azure = new Azure();
        File.WriteAllText(Path.Combine(_dir.Path, "probe.module.bicep"), "// a module");
        var manifest = Calls(more: """, "probe": { "type": "azure.bicep.v0", "path": "probe.module.bicep", "params": { "url": "{api.bindings.http.url}" } }""")
            .WithAzureModules(_dir.Path);

        await ProvisionAsync(azure, manifest);

        azure.Steps.ShouldBe(["env", "probe"]);
        azure.Deployed.Single().Parameters["url"]!.ToString().ShouldBe($"https://api.{Domain}");
    }

    [Fact]
    public async Task AnEnvironmentWithoutADomain_StopsTheApply()
    {
        var azure = new Azure { Environment = Azure.Env(null) };
        azure.Environment["properties"]!["defaultDomain"] = null;

        (await Should.ThrowAsync<InvalidOperationException>(() => ProvisionAsync(azure, Calls()))).Message.ShouldContain("default domain");
    }
}
