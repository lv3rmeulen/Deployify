using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

public sealed class ChangeSetBuilderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeRailwayApi _railway = new();

    private async Task<(GeneratedRailwayApp App, LocalChangeSet Local)> Build(System.Action<RailwayTargetConfig>? configure = null)
    {
        var config = RailwayFixtures.Config(configure);
        var cfg = RailwayTargetConfig.From(config);
        var app = await new RailwayGenerator().GenerateAsync(RailwayFixtures.ShopManifest(), config, cfg, _ => null, Ct);
        var live = new LiveEnvironment(
            await _railway.GetEnvironmentAsync(FakeRailwayApi.EnvironmentId, Ct),
            await _railway.ListServicesAsync(RailwayFixtures.ProjectId, Ct));
        return (app, ChangeSetBuilder.Build(app, live, cfg));
    }

    private static string[] Kinds(LocalChangeSet local)
        => [.. local.Changes.Select(c => $"{c!["kind"]} {c["address"]}{(c["field"] is { } f ? " " + f : "")}{(c["variable"] is { } v ? " " + v : "")}")];

    /// <summary>Puts a resource into the fake as it would be after Deployify created it.</summary>
    private string Deployed(RailwayResource resource, string owner = "deployify")
    {
        var config = new JsonObject
        {
            ["source"] = new JsonObject { ["image"] = resource.Image },
            ["deploy"] = resource.Node["deploy"]?.DeepClone(),
            ["variables"] = new JsonObject(resource.Variables.Select(kv =>
                System.Collections.Generic.KeyValuePair.Create(kv.Key, (JsonNode?)new JsonObject { ["value"] = kv.Value!["value"]!.DeepClone() })))
        };
        if (resource.PublicPort is { } port)
        {
            config["networking"] = new JsonObject { ["serviceDomains"] = new JsonObject { [$"{resource.Name}.up.railway.app"] = new JsonObject { ["port"] = port } } };
        }

        return _railway.AddService(resource.Name, config, owner, resource.Type, template: resource.Type == "database");
    }

    [Fact]
    public async Task AnEmptyEnvironment_GetsEverythingCreated()
    {
        var (_, local) = await Build();

        Kinds(local).ShouldBe([
            "resource.create service.catalog",
            "resource.create service.api",
            "resource.create service.orders",
            "resource.create database.pg",
            "resource.update database.pg source",
            "resource.create database.cache",
            "resource.update database.cache source"
        ]);
        local.ChangeSet["partial"]!.GetValue<string>().ShouldBe("deployify");
        local.ChangeSet["version"]!.GetValue<int>().ShouldBe(1);
        local.ChangeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>())
            .ShouldBe(["service.catalog", "service.api", "service.orders", "database.pg", "database.cache"]);
        local.MissingDomains.ShouldBe(["api"]);
        local.NeedsClaim.ShouldBeTrue();
    }

    [Fact]
    public async Task WhatDeployifyDeployed_HasNoChanges()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        var (_, local) = await Build();

        local.Changes.ShouldBeEmpty();
        local.MissingDomains.ShouldBeEmpty();
        local.NeedsClaim.ShouldBeFalse();
    }

    [Fact]
    public async Task AMaskedVariable_IsSetAnyway_ForRailwaysPreviewToCompare()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        _railway.ServiceConfig("api")["variables"]!["API_KEY"]!["value"] = "*****";

        var (_, local) = await Build();

        Kinds(local).ShouldBe(["variable.set service.api API_KEY"]);
    }

    [Fact]
    public async Task AVariableAddedInTheDashboard_IsDeleted_AndOtherDeploySettingsAreKept()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        _railway.ServiceConfig("catalog")["variables"]!["DEBUG"] = new JsonObject { ["value"] = "1" };
        _railway.ServiceConfig("catalog")["deploy"]!["sleepApplication"] = true;

        var (_, local) = await Build();

        Kinds(local).ShouldBe(["variable.delete service.catalog DEBUG"]);
    }

    [Fact]
    public async Task ANewImage_UpdatesTheSource()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        _railway.ServiceConfig("catalog")["source"]!["image"] = "ghcr.io/acme/catalog:2.0";

        var (_, local) = await Build();

        Kinds(local).ShouldBe(["resource.update service.catalog source"]);
        local.Changes[0]!["after"]!.ToJsonString().ShouldBe("""{"type":"image","image":"ghcr.io/acme/catalog:2.1"}""");
    }

    [Fact]
    public async Task Replicas_StayInTheServicesOnlyRegion()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        _railway.ServiceConfig("catalog")["deploy"] = new JsonObject
        {
            ["multiRegionConfig"] = new JsonObject { ["us-east4-eqdc4a"] = new JsonObject { ["numReplicas"] = 1 } }
        };

        var (_, unchanged) = await Build();
        var (_, scaled) = await Build(c => c.Services["catalog"] = new RailwayServiceConfig { Replicas = 2 });

        unchanged.Changes.ShouldBeEmpty();
        Kinds(scaled).ShouldBe(["resource.update service.catalog deploy"]);
        scaled.Changes[0]!["after"]!.ToJsonString().ShouldBe("""{"multiRegionConfig":{"us-east4-eqdc4a":{"numReplicas":2}}}""");
    }

    [Fact]
    public async Task MovingRegion_ClearsTheOldOne()
    {
        var (app, _) = await Build();
        Deployed(app.Find("service.catalog")!);
        _railway.ServiceConfig("catalog")["deploy"] = new JsonObject
        {
            ["multiRegionConfig"] = new JsonObject { ["us-east4-eqdc4a"] = new JsonObject { ["numReplicas"] = 1 } }
        };

        var (_, local) = await Build(c => c.Region = "europe-west4-drams3a");

        local.Changes.Single(c => c!["address"]!.GetValue<string>() == "service.catalog")!["after"]!.ToJsonString()
            .ShouldBe("""{"multiRegionConfig":{"us-east4-eqdc4a":null,"europe-west4-drams3a":{"numReplicas":1}}}""");
    }

    [Fact]
    public async Task AServiceDeployifyDidntCreate_IsBlocked_UnlessAdopted()
    {
        _railway.AddService("catalog", new JsonObject { ["source"] = new JsonObject { ["image"] = "ghcr.io/acme/catalog:1.0" } });

        var (_, blocked) = await Build();
        var (_, adopted) = await Build(c => c.Adopt.Add("catalog"));

        blocked.Blocked["catalog"].ShouldContain("Add \"catalog\" to TargetConfig.railway.Adopt");
        blocked.Changes.ShouldNotContain(c => c!["address"]!.GetValue<string>() == "service.catalog");
        blocked.ChangeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldNotContain("service.catalog");
        adopted.Blocked.ShouldBeEmpty();
        adopted.Changes.ShouldContain(c => c!["address"]!.GetValue<string>() == "service.catalog" && c["field"]!.GetValue<string>() == "source");
    }

    [Fact]
    public async Task AServiceOwnedByAnotherPartial_IsBlocked_EvenWhenAdopted()
    {
        _railway.AddService("catalog", new JsonObject(), owner: "platform");

        var (_, local) = await Build(c => c.Adopt.Add("catalog"));

        local.Blocked["catalog"].ShouldBe("it is managed by Railway IaC partial 'platform'");
    }

    [Fact]
    public async Task NothingIsDeleted_AndOwnedLeftoversAreLeftForPrune()
    {
        _railway.AddService("legacy", new JsonObject(), owner: "deployify");
        _railway.AddService("handmade", new JsonObject());
        _railway.AddService("theirs", new JsonObject(), owner: "platform");

        var (_, local) = await Build();

        local.Changes.ShouldNotContain(c => c!["kind"]!.GetValue<string>() == "resource.delete");
        local.Orphans.ShouldBe(["legacy"]);
        local.ChangeSet["declared"]!.AsArray().Select(a => a!.GetValue<string>()).ShouldContain("service.legacy");
    }

    [Fact]
    public async Task ADatabasesImage_IsLeftAlone()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources)
        {
            Deployed(resource);
        }

        _railway.ServiceConfig("pg")["source"]!["image"] = "ghcr.io/railwayapp-templates/postgres-ssl:16";

        var (_, local) = await Build();

        local.Changes.ShouldBeEmpty();
        local.Notes.ShouldHaveSingleItem().ShouldStartWith("pg runs ghcr.io/railwayapp-templates/postgres-ssl:16 on Railway");
    }

    [Fact]
    public async Task Entries_ShowSecretsMasked_AndBlockedAsUnknown()
    {
        var (app, _) = await Build();
        foreach (var resource in app.Resources.Where(r => r.Name != "orders"))
        {
            Deployed(resource);
        }

        _railway.AddService("orders", new JsonObject());
        _railway.ServiceConfig("api")["variables"]!["API_KEY"]!["value"] = "old";
        var (generated, local) = await Build();

        var entries = ChangeSetBuilder.Entries(generated, local.Changes, local, new System.Collections.Generic.Dictionary<string, string>());

        entries.Single(e => e.ServiceName == "api").ShouldSatisfyAllConditions(
            e => e.Kind.ShouldBe(DiffKind.Changed),
            e => e.Field.ShouldBe("variables.API_KEY"),
            e => e.NewValue.ShouldBe("(secret)"));
        entries.Single(e => e.ServiceName == "orders").Kind.ShouldBe(DiffKind.Unknown);
        entries.Single(e => e.ServiceName == "catalog").Kind.ShouldBe(DiffKind.Unchanged);
    }
}
