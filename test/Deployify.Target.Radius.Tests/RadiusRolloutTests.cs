using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Radius.Tests;

/// <summary>
/// Health-gated rollouts on Radius: a rad deploy per container that leaves the others alone, the
/// container's provisioning state and image as its health, and a rollback that deploys the
/// container as rad resource show printed it.
/// </summary>
public sealed class RadiusRolloutTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _output = Path.Combine(Path.GetTempPath(), "deployify-radius-rollout-" + Path.GetRandomFileName());

    /// <summary>What rad resource show answers per container: its properties.</summary>
    private readonly Dictionary<string, JsonObject> _containers = new(StringComparer.Ordinal);

    /// <summary>The Bicep file each rad deploy was given.</summary>
    private readonly List<string> _deployed = [];

    private readonly FakeRad _rad;

    public RadiusRolloutTests()
    {
        _rad = new FakeRad(spec =>
        {
            var args = spec.Args;
            if (args[0] == "deploy")
            {
                _deployed.Add(File.ReadAllText(Path.Combine(spec.WorkingDirectory!, args[1])));
                return FakeRad.Ok();
            }

            if (args is ["resource", "list", ..])
            {
                return FakeRad.Ok(new JsonArray([.. _containers.Keys.Select(k => (JsonNode)new JsonObject { ["name"] = k })]).ToJsonString());
            }

            if (args is ["resource", "show", _, var name, ..])
            {
                return _containers.TryGetValue(name, out var properties)
                    ? FakeRad.Ok(new JsonObject { ["name"] = name, ["properties"] = properties.DeepClone() }.ToJsonString())
                    : FakeRad.Fail($"resource {name} not found");
            }

            return FakeRad.Ok();
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }

    private RadiusDeploymentTarget Target() => new(Substitute.For<IPublisher>(), _rad, NullLogger<RadiusDeploymentTarget>.Instance);

    private static JsonObject Container(string image, string state = "Succeeded") => new()
    {
        ["application"] = "/planes/radius/local/resourcegroups/shop-prod/providers/Applications.Core/applications/deployify-prod",
        ["provisioningState"] = state,
        ["container"] = new JsonObject
        {
            ["image"] = image,
            ["env"] = new JsonObject { ["MODE"] = new JsonObject { ["value"] = "it's 1.5" } },
            ["ports"] = new JsonObject { ["http"] = new JsonObject { ["containerPort"] = 8080 } }
        },
        ["status"] = new JsonObject { ["outputResources"] = new JsonArray() }
    };

    [Fact]
    public async Task EachContainer_IsDeployedOnItsOwn_KeepingTheOtherContainersRoutes()
    {
        _containers["api"] = Container("registry.example.com/shop/api:0.9");

        var applied = await Target().ApplyServiceAsync(RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, "cache", Ct);

        applied.Success.ShouldBeTrue(applied.Error);
        applied.Revision.ShouldBe("docker.io/library/redis:7");
        var bicep = _deployed.ShouldHaveSingleItem();
        bicep.ShouldContain("name: 'cache'");
        bicep.ShouldNotContain("name: 'api'");
        bicep.ShouldContain("destination: 'http://api:"); // the gateway keeps the api's route
    }

    [Fact]
    public async Task ANewContainer_LeavesOutTheRoutesOfContainersThatDontExistYet()
    {
        await Target().ApplyServiceAsync(RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, "cache", Ct);

        _deployed.Single().ShouldNotContain("http://api:");
    }

    [Theory]
    [InlineData("Succeeded", "docker.io/library/redis:7", HealthState.Healthy)]
    [InlineData("Updating", "docker.io/library/redis:7", HealthState.Progressing)]
    [InlineData("Failed", "docker.io/library/redis:7", HealthState.Failed)]
    [InlineData("Succeeded", "docker.io/library/redis:6", HealthState.Failed)]
    public async Task Observe_ReadsTheProvisioningStateAndImage(string state, string image, HealthState expected)
    {
        _containers["cache"] = Container(image, state);

        (await Target().ObserveAsync(RadiusFixtures.Config(), "cache", "docker.io/library/redis:7", Ct)).State.ShouldBe(expected);
    }

    [Fact]
    public async Task Restore_DeploysTheContainerAsItWas()
    {
        _containers["cache"] = Container("docker.io/library/redis:6");
        var target = Target();
        var snapshot = await target.CaptureAsync(RadiusFixtures.Manifest(), RadiusFixtures.Config(), "cache", Ct);
        _containers["cache"] = Container("docker.io/library/redis:7");

        var restoring = await target.RestoreAsync(RadiusFixtures.Config(), snapshot, Ct);

        snapshot.Existed.ShouldBeTrue();
        restoring.ShouldBe("docker.io/library/redis:6");
        var bicep = _deployed.ShouldHaveSingleItem();
        bicep.ShouldContain("image: 'docker.io/library/redis:6'");
        bicep.ShouldContain("value: 'it\\'s 1.5'");
        bicep.ShouldContain("containerPort: 8080");
        bicep.ShouldContain("application: app.id");
        bicep.ShouldNotContain("provisioningState");
        bicep.ShouldNotContain("outputResources");
    }

    [Fact]
    public async Task Restore_OfANewContainer_DeletesIt()
    {
        var target = Target();
        var snapshot = await target.CaptureAsync(RadiusFixtures.Manifest(), RadiusFixtures.Config(), "cache", Ct);

        (await target.RestoreAsync(RadiusFixtures.Config(), snapshot, Ct)).ShouldBeNull();

        snapshot.Existed.ShouldBeFalse();
        _rad.Calls.ShouldContain(c => c.Args.Take(4).SequenceEqual(new[] { "resource", "delete", "Applications.Core/containers", "cache" }));
    }

    [Fact]
    public async Task WithoutRad_ThereIsNoRollout()
    {
        var missing = new RadiusDeploymentTarget(Substitute.For<IPublisher>(), new FakeRad(_ => throw new ToolNotFoundException("rad")),
            NullLogger<RadiusDeploymentTarget>.Instance);

        (await missing.GetUnavailableReasonAsync(RadiusFixtures.Config(), Ct))!.ShouldContain("Install the Radius CLI");
    }
}
