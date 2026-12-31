using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// Without <c>subscriptionId</c>, generate and validate take the Azure CLI's current subscription, as plan
/// and apply do, so the specs they write have the environment ID.
/// </summary>
public sealed class AcaSubscriptionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Subscription = "11111111-2222-3333-4444-555555555555";

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };

    private static FakeProcessRunner SignedIn() => new FakeProcessRunner().When(["account", "show"], new ProcessResult(0, Subscription + "\n", ""));

    private static FakeProcessRunner SignedOut()
        => new FakeProcessRunner().When(["account", "show"], new ProcessResult(1, "", "ERROR: Please run 'az login' to setup account."));

    private static async Task<string?> EnvironmentIdAsync(string path)
        => JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!["properties"]!["environmentId"]?.GetValue<string>();

    [Fact]
    public async Task Generate_TakesTheCurrentSubscription()
    {
        using var dir = new AcaFixtures.TempDir();

        var paths = await Target(SignedIn()).GenerateAsync(AcaFixtures.SingleService("api"), AcaFixtures.AcaConfig(subscriptionId: ""), dir.Path, Ct);

        (await EnvironmentIdAsync(paths.Single())).ShouldBe(
            $"/subscriptions/{Subscription}/resourceGroups/test-rg/providers/Microsoft.App/managedEnvironments/test-env");
    }

    [Fact]
    public async Task Generate_WithoutAnySubscription_StillWritesTheSpecs()
    {
        using var dir = new AcaFixtures.TempDir();

        var paths = await Target(SignedOut()).GenerateAsync(AcaFixtures.SingleService("api"), AcaFixtures.AcaConfig(subscriptionId: ""), dir.Path, Ct);

        (await EnvironmentIdAsync(paths.Single())).ShouldBeNull();
    }

    [Fact]
    public async Task Generate_WithASubscription_DoesntAskTheCli()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = SignedIn();

        await Target(fake).GenerateAsync(AcaFixtures.SingleService("api"), AcaFixtures.AcaConfig(), dir.Path, Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("account"));
    }

    [Fact]
    public async Task Validate_TakesTheCurrentSubscription()
    {
        using var dir = new AcaFixtures.TempDir();

        var results = await Target(SignedIn()).ValidateAsync(AcaFixtures.SingleService("api"), AcaFixtures.AcaConfig(subscriptionId: ""), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
        (await EnvironmentIdAsync(results.Single().ArtifactName)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Validate_WithoutAnySubscription_DoesntCallTheMissingEnvironmentIdAnError()
    {
        using var dir = new AcaFixtures.TempDir();

        var results = await Target(SignedOut()).ValidateAsync(AcaFixtures.SingleService("api"), AcaFixtures.AcaConfig(subscriptionId: ""), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
    }

    [Fact]
    public async Task ValidateAppSpec_StillRequiresTheEnvironmentId_ByDefault()
    {
        using var dir = new AcaFixtures.TempDir();
        var spec = Path.Combine(dir.Path, "api.containerapp.json");
        await File.WriteAllTextAsync(spec, """{"name":"api","location":"eastus","properties":{"template":{"containers":[]}}}""", Ct);
        var client = new AcaCliClient(new AcaTargetConfig(), NullLogger.Instance, new FakeProcessRunner());

        (await client.ValidateAppSpecAsync(spec, Ct)).ShouldBe(["Missing required field: properties.environmentId"]);
        (await client.ValidateAppSpecAsync(spec, Ct, requireEnvironmentId: false)).ShouldBeEmpty();
    }
}
