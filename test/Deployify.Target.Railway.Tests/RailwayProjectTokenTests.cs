using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>A project token reaches one Railway environment, which has to be the one the config asks for.</summary>
public sealed class RailwayProjectTokenTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RailwayFixtures.TempDir _dir = new();
    private readonly FakeRailwayApi _api = new();
    private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => _dir.Dispose();

    private RailwayDeploymentTarget Target(Func<string, string?>? variables = null)
        => new(Substitute.For<IPublisher>(), NullLogger<RailwayDeploymentTarget>.Instance)
        {
            ApiFactory = _ => _api,
            GetVariable = variables ?? (name => name == "RAILWAY_API_TOKEN" ? RailwayFixtures.Token : null),
            PollInterval = TimeSpan.Zero,
            Now = () => _now += TimeSpan.FromSeconds(1),
            DeploymentStartTimeout = TimeSpan.FromSeconds(30)
        };

    private RailwayDeploymentTarget WithProjectToken()
    {
        _api.TokenScope = new RailwayScope(RailwayFixtures.ProjectId, FakeRailwayApi.EnvironmentId);
        return Target(name => name == "RAILWAY_TOKEN" ? "project-token" : null);
    }

    private static EnvironmentConfig Named(string name, Action<RailwayTargetConfig>? configure = null)
    {
        var config = RailwayFixtures.Config(configure);
        config.Name = name;
        return config;
    }

    [Fact]
    public async Task APrEnvironment_IsRefused_InsteadOfDeployingOverTheTokensEnvironment()
    {
        var target = WithProjectToken();
        var pr = Named("pr-42", c => c.CreateEnvironment = true);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => target.ApplyAsync(RailwayFixtures.ShopManifest(), pr, _dir.Path, Ct));

        ex.Message.ShouldBe("RAILWAY_TOKEN is a token for environment 'prod', but this deploys to Railway environment 'pr-42'. " +
                            "A project token can't create environments: set RAILWAY_API_TOKEN to an account or workspace token instead.");
        _api.Applied.ShouldBeEmpty();
    }

    [Fact]
    public async Task DestroyingAPrEnvironment_LeavesTheTokensEnvironmentAlone()
    {
        var target = WithProjectToken();
        await target.ApplyAsync(RailwayFixtures.ShopManifest(), Named("prod"), _dir.Path, Ct);
        var pr = Named("pr-42", c => c.CreateEnvironment = true);

        await Should.ThrowAsync<InvalidOperationException>(() => target.ListManagedAsync(pr, Ct));
        await Should.ThrowAsync<InvalidOperationException>(
            () => target.DeleteServiceAsync(pr, "pg", new DeleteOptions { RemoveVolumes = true }, Ct));

        _api.Services.Count.ShouldBe(5);
    }

    [Fact]
    public async Task AnotherName_IsRefused_AndSaysWhatToSet()
    {
        var target = WithProjectToken();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => target.PlanAsync(RailwayFixtures.ShopManifest(), Named("production"), _dir.Path, Ct));

        ex.Message.ShouldEndWith("Use a token for that environment, or set TargetConfig.railway.Environment to 'prod' to deploy there.");
    }

    [Theory]
    [InlineData("Prod")]
    [InlineData(FakeRailwayApi.EnvironmentId)]
    public async Task TheTokensEnvironment_ByNameOrId_Works(string environment)
    {
        var plan = await WithProjectToken().PlanAsync(
            RailwayFixtures.ShopManifest(), Named("production", c => c.Environment = environment), _dir.Path, Ct);

        plan.ToCreate.Count.ShouldBe(5);
    }
}
