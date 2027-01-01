using System;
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

/// <summary>The registry of the images: created by publish when nobody has it, and otherwise left as it is.</summary>
public sealed class AcaRegistryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ProcessResult s_notFound = new(1, "", "The resource with name 'shop1' and type 'Microsoft.ContainerRegistry/registries' could not be found in subscription");

    private static FakeProcessRunner Azure(ProcessResult show, string nameFree = "true") => new FakeProcessRunner()
        .When(["acr", "show"], show)
        .When(["acr", "check-name"], new ProcessResult(0, nameFree + "\n", ""))
        .When(["group", "exists"], new ProcessResult(0, "false\n", ""));

    private static EnvironmentConfig Config(string? registry = "shop1.azurecr.io/web", string? acr = "shop1.azurecr.io")
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = "prod";
        config.ContainerRegistry = registry;
        config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(new AcaTargetConfig
        {
            SubscriptionId = "sub", ResourceGroup = "shop", Location = "westeurope", AcrLoginServer = acr
        });
        return config;
    }

    private static async Task<IPublisher> PublishAsync(FakeProcessRunner azure, EnvironmentConfig? config = null, AspireManifest? manifest = null)
    {
        var publisher = Substitute.For<IPublisher>();
        publisher.WhenForAnyArgs(p => p.PublishAsync(default!, default!, default!, default)).Do(_ => azure.Calls.Add(new ProcessSpec("push", [])));
        await new AcaDeploymentTarget(publisher, NullLogger<AcaDeploymentTarget>.Instance) { Runner = azure }
            .PublishAsync(manifest ?? AcaFixtures.SingleService(), config ?? Config(), "/app", Ct);
        return publisher;
    }

    private static string[] Steps(FakeProcessRunner azure)
        => [.. azure.Calls.Where(c => c.Args.Count == 0 || c.Args[1] is "create" or "login").Select(c => c.Args.Count == 0 ? "push" : $"{c.Args[0]} {c.Args[1]}")];

    [Fact]
    public async Task AMissingRegistry_IsCreated_BeforeTheImagesArePushed()
    {
        var azure = Azure(s_notFound);

        await PublishAsync(azure);

        Steps(azure).ShouldBe(["group create", "acr create", "acr login", "push"]);
        string.Join(' ', azure.Single("acr", "create").Args).ShouldContain(
            "--name shop1 --resource-group shop --location westeurope --sku Basic --admin-enabled false --tags deployify-managed-by=deployify");
        string.Join(' ', azure.Single("group", "create").Args).ShouldNotContain("deployify-env", Case.Sensitive, "destroy must never take it for an environment's own");
    }

    [Fact]
    public async Task ARegistryOfDeployifys_IsSignedInToEachTime()
    {
        var azure = Azure(new ProcessResult(0, """{ "deployify-managed-by": "deployify" }""", ""));

        await PublishAsync(azure);

        Steps(azure).ShouldBe(["acr login", "push"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{ "team": "web" }""")]
    public async Task SomeoneElsesRegistry_IsLeftAlone_WithItsSignIn(string tags)
    {
        var azure = Azure(new ProcessResult(0, tags, ""));

        await PublishAsync(azure);

        Steps(azure).ShouldBe(["push"]);
    }

    /// <summary>A CI identity that may only push gets "not found" for a registry that is there.</summary>
    [Fact]
    public async Task ARegistryItMayNotLookAt_IsUsed_AndNotCreated()
    {
        var azure = Azure(s_notFound, nameFree: "false");

        await PublishAsync(azure);

        Steps(azure).ShouldBe(["push"]);
    }

    [Fact]
    public async Task WhenAzureDoesntSayWhetherTheNameIsFree_NothingIsCreated()
    {
        var azure = Azure(s_notFound).When(["acr", "check-name"], new ProcessResult(1, "", "AuthorizationFailed"));

        await PublishAsync(azure);

        Steps(azure).ShouldBe(["push"]);
    }

    [Theory]
    [InlineData("ghcr.io/shop", "shop1.azurecr.io")]
    [InlineData("shop1.azurecr.io", null)]
    [InlineData("shop1-abc123.azurecr.io", "shop1-abc123.azurecr.io")]
    public async Task ARegistryThatIsntDeployifysToMake_IsntLookedAt(string registry, string? acr)
    {
        var azure = Azure(s_notFound);

        await PublishAsync(azure, Config(registry, acr));

        azure.Calls.ShouldHaveSingleItem().FileName.ShouldBe("push");
    }

    [Theory]
    [InlineData(null, "<name>.azurecr.io")]
    [InlineData("shop1.azurecr.io", "\"shop1.azurecr.io\"")]
    public async Task WithoutARegistry_PublishSaysWhatToSet_InsteadOfDeployingImagesNobodyHas(string? acr, string expected)
        => (await Should.ThrowAsync<InvalidOperationException>(() => PublishAsync(Azure(s_notFound), Config(null, acr)))).Message.ShouldContain(expected);

    [Fact]
    public async Task ContainersWithAnImage_NeedNoRegistry()
    {
        var azure = Azure(s_notFound);

        await PublishAsync(azure, Config(null, null), AcaFixtures.SingleService(type: "container.v0"));

        azure.Calls.ShouldHaveSingleItem().FileName.ShouldBe("push");
    }

    [Fact]
    public async Task Podman_IsSignedInInsteadOfDocker()
    {
        var azure = Azure(s_notFound);
        var config = Config();
        config.ContainerRuntime = ContainerRuntime.Podman;

        await PublishAsync(azure, config);

        azure.Single("acr", "login").Env!["DOCKER_COMMAND"].ShouldBe("podman");
    }
}
