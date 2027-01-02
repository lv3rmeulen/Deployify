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

/// <summary>A deployed Railway database never turns into a container in place, or the other way around.</summary>
public sealed class RailwayDatabaseModeTests : IDisposable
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

    private static EnvironmentConfig Container()
        => RailwayFixtures.Config(c => c.Databases["pg"] = new RailwayDatabaseConfig { Mode = RailwayDatabaseMode.Container });

    [Fact]
    public async Task ADeployedDatabase_IsNotTurnedIntoAContainer()
    {
        var target = Target();
        await target.ApplyAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct);
        _api.ServiceConfig("pg")["variables"] = new JsonObject { ["PGDATA"] = new JsonObject { ["value"] = "/var/lib/postgresql/data/pgdata" } };
        var before = _api.ServiceConfig("pg").ToJsonString();
        _api.Applied.Clear();

        var plan = await target.PlanAsync(RailwayFixtures.ShopManifest(), Container(), _dir.Path, Ct);
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => target.ApplyAsync(RailwayFixtures.ShopManifest(), Container(), _dir.Path, Ct));

        plan.Unknown.ShouldHaveSingleItem().ServiceName.ShouldBe("pg");
        ex.Message.ShouldContain("pg: it is deployed as a Railway database");
        ex.Message.ShouldContain("Set Databases.pg.Mode back to \"Railway\"");
        _api.Applied.ShouldBeEmpty();
        _api.ServiceConfig("pg").ToJsonString().ShouldBe(before);
    }

    [Fact]
    public async Task ADeployedContainer_IsNotTurnedIntoADatabase()
    {
        var target = Target();
        await target.ApplyAsync(RailwayFixtures.ShopManifest(), Container(), _dir.Path, Ct);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => target.ApplyAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct));

        ex.Message.ShouldContain("pg: it is deployed as a container");
        _api.Applied.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task DeletedInRailway_TheOtherModeDeploys()
    {
        var target = Target();
        await target.ApplyAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct);
        var pg = _api.Services.Single(s => s.Name == "pg");
        _api.Services.Remove(pg);
        _api.Config["services"]!.AsObject().Remove(pg.Id);
        // Its old ownership entry may still be listed: it says nothing about the service created after it.

        await target.ApplyAsync(RailwayFixtures.ShopManifest(), Container(), _dir.Path, Ct);

        _api.ServiceConfig("pg")["source"]!["image"]!.GetValue<string>().ShouldBe("docker.io/library/postgres:17.6");
        (await target.PlanAsync(RailwayFixtures.ShopManifest(), Container(), _dir.Path, Ct)).IsUpToDate.ShouldBeTrue();
    }
}
