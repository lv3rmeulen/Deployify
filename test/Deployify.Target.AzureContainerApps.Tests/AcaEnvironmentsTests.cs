using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>An AppHost that spreads its services over Container Apps environments, which Deployify would put in one.</summary>
public sealed class AcaEnvironmentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Service(string name, string environment) => $$$"""
        "{{{name}}}": { "type": "project.v1", "path": "../A/A.csproj", "deployment": { "type": "azure.bicep.v0", "path": "{{{name}}}.bicep", "params": {
          "{{{environment}}}_outputs_id": "{{{{environment}}}.outputs.AZURE_CONTAINER_APPS_ENVIRONMENT_ID}",
          "{{{environment}}}_outputs_registry": "{{{{environment}}}.outputs.AZURE_CONTAINER_REGISTRY_ENDPOINT}" } } }
        """;

    private static AspireManifest Manifest(params (string Service, string Environment)[] services)
        => JsonSerializer.Deserialize<AspireManifest>($$"""{ "resources": { {{string.Join(",", services.Select(s => Service(s.Service, s.Environment)))}} } }""")!;

    private static AcaDeploymentTarget Target()
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = new FakeProcessRunner() };

    private static EnvironmentConfig Config(params string[] ignore)
    {
        var config = AcaFixtures.AcaConfig();
        config.IgnoreResources.AddRange(ignore);
        return config;
    }

    [Fact]
    public async Task ServicesKeptApart_StopPlanAndGenerate_AndFailValidate()
    {
        using var dir = new AcaFixtures.TempDir();
        var manifest = Manifest(("web", "public"), ("api", "private"), ("worker", "private"));

        var plan = await Should.ThrowAsync<InvalidOperationException>(() => Target().PlanAsync(manifest, Config(), dir.Path, Ct));
        var generate = await Should.ThrowAsync<InvalidOperationException>(() => Target().GenerateAsync(manifest, Config(), dir.Path, Ct));
        var validate = await Target().ValidateAsync(manifest, Config(), dir.Path, Ct);

        plan.Message.ShouldContain("private (api, worker), public (web)");
        plan.Message.ShouldContain("ignoreResources: public.");
        generate.Message.ShouldBe(plan.Message);
        validate.SelectMany(v => v.Errors).ShouldContain(plan.Message);
    }

    [Theory]
    [InlineData("public")]
    [InlineData("private")]
    public async Task IgnoringTheOthers_PutsThemAllInOne(string ignored)
    {
        using var dir = new AcaFixtures.TempDir();

        var paths = await Target().GenerateAsync(Manifest(("web", "public"), ("api", "private")), Config(ignored), dir.Path, Ct);

        paths.Count.ShouldBe(2);
    }

    [Fact]
    public void OneEnvironment_OrNone_IsFine()
    {
        AcaDeploymentTarget.EnvironmentsProblem(Manifest(("web", "aca"), ("api", "aca")), []).ShouldBeNull();
        AcaDeploymentTarget.EnvironmentsProblem(AcaFixtures.SimpleManifest(), []).ShouldBeNull();
    }
}
