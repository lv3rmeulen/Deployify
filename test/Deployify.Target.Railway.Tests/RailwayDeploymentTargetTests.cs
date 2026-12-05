using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

public sealed class RailwayDeploymentTargetTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RailwayFixtures.TempDir _dir = new();
    private readonly FakeRailwayApi _api = new();
    private readonly RecordingLogger _log = new();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();
    private readonly List<RailwayToken> _tokens = [];

    public void Dispose() => _dir.Dispose();

    private RailwayDeploymentTarget Target(string? token = RailwayFixtures.Token, string? projectToken = null) => new(_publisher, _log)
    {
        ApiFactory = t =>
        {
            _tokens.Add(t);
            return _api;
        },
        GetVariable = name => name switch
        {
            "RAILWAY_API_TOKEN" => token,
            "RAILWAY_TOKEN" => projectToken,
            _ => null
        },
        PollInterval = TimeSpan.Zero
    };

    private Task<PlanResult> Plan(EnvironmentConfig? config = null, RailwayDeploymentTarget? target = null)
        => (target ?? Target()).PlanAsync(RailwayFixtures.ShopManifest(), config ?? RailwayFixtures.Config(), _dir.Path, Ct);

    private Task<IReadOnlyList<DeploymentResult>> Apply(EnvironmentConfig? config = null, RailwayDeploymentTarget? target = null)
        => (target ?? Target()).ApplyAsync(RailwayFixtures.ShopManifest(), config ?? RailwayFixtures.Config(), _dir.Path, Ct);

    // ── Ping ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ping_WithoutAToken_SaysWhichVariablesToSet()
    {
        var (ok, error) = await Target(token: null).PingAsync(RailwayFixtures.Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldStartWith("Set RAILWAY_API_TOKEN to a Railway account or workspace token, or RAILWAY_TOKEN");
    }

    [Fact]
    public async Task Ping_ChecksTheProject_AndPassesOnTheAnswer()
    {
        _api.PingError = "Railway rejected the token, or it has no access to this project.";

        (await Target().PingAsync(RailwayFixtures.Config(), Ct)).ShouldBe((false, _api.PingError));
        _api.Calls.ShouldBe([$"ping {RailwayFixtures.ProjectId}"]);
    }

    // ── Validate ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Validate_WithoutAToken_RunsTheLocalChecksOnly()
    {
        var results = await Target(token: null).ValidateAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct);

        results.ShouldHaveSingleItem().IsValid.ShouldBeTrue();
        _api.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Validate_ReportsAnEnvironmentThatDoesntExist()
    {
        var config = RailwayFixtures.Config(c => c.Environment = "staging");

        var results = await Target().ValidateAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, Ct);

        results.Single().Errors.ShouldHaveSingleItem().ShouldStartWith("Railway project proj-1 has no environment 'staging'");
    }

    [Fact]
    public async Task Validate_ReportsAServiceItCantTouch()
    {
        _api.AddService("catalog", new JsonObject(), owner: "platform");

        var results = await Target().ValidateAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct);

        results.Single().Errors.ShouldBe(["catalog: it is managed by Railway IaC partial 'platform'."]);
    }

    // ── Plan ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plan_ForAnEmptyEnvironment_CreatesEverything_AndWritesTheFile()
    {
        var plan = await Plan();

        plan.ToCreate.ShouldBe(["catalog", "api", "orders", "pg", "cache"]);
        plan.Unknown.ShouldBeEmpty();
        File.Exists(Path.Combine(_dir.Path, "railway.prod.json")).ShouldBeTrue();
        _api.Previewed.ShouldHaveSingleItem();
        _api.Applied.ShouldBeEmpty();
        _log.Lines.ShouldContain("Apply will generate a public Railway domain for api.");
    }

    [Fact]
    public async Task Plan_AfterApply_IsUpToDate()
    {
        await Apply();

        var plan = await Plan();

        plan.IsUpToDate.ShouldBeTrue(string.Join(", ", plan.ToUpdate));
        plan.Unchanged.Count.ShouldBe(5);
    }

    [Fact]
    public async Task Plan_ComparesMaskedSecrets_ThroughRailwaysPreview()
    {
        await Apply();
        _api.Masked.Add(("api", "API_KEY"));

        (await Plan()).IsUpToDate.ShouldBeTrue();

        var rotated = RailwayFixtures.Config();
        rotated.Parameters["api-key"] = "rotated";
        (await Plan(rotated)).ToUpdate.ShouldBe(["api"]);
    }

    [Fact]
    public async Task Plan_UsesTheEnvironmentByName_AndSaysWhichOnesExist()
    {
        var config = RailwayFixtures.Config(c => c.Environment = "staging");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan(config));

        ex.Message.ShouldBe($"Railway project {RailwayFixtures.ProjectId} has no environment 'staging' (it has prod). " +
                            "Create it in Railway, set TargetConfig.railway.Environment, or set CreateEnvironment to let Deployify create it.");
    }

    [Fact]
    public async Task Plan_WithAnAccountToken_NeedsTheProject()
    {
        var config = RailwayFixtures.Config(c => c.ProjectId = null);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan(config));

        ex.Message.ShouldStartWith("Set TargetConfig.railway.ProjectId");
    }

    [Fact]
    public async Task Plan_WithAProjectToken_UsesItsProjectAndEnvironment()
    {
        _api.TokenScope = new RailwayScope(RailwayFixtures.ProjectId, FakeRailwayApi.EnvironmentId);
        var config = RailwayFixtures.Config(c => c.ProjectId = null);

        var plan = await Plan(config, Target(token: null, projectToken: "project-token"));

        plan.ToCreate.Count.ShouldBe(5);
        _tokens.ShouldHaveSingleItem().ShouldBe(new RailwayToken("project-token", IsProjectToken: true));
    }

    [Fact]
    public async Task Plan_WithStagedChanges_ShowsTheAffectedServicesAsUnknown()
    {
        await Apply();
        var api = _api.Services.Single(s => s.Name == "api").Id;
        _api.Staged = new JsonObject { ["services"] = new JsonObject { [api] = new JsonObject { ["variables"] = new JsonObject() } } };

        var plan = await Plan();

        plan.Unknown.ShouldHaveSingleItem().ShouldBe(new PlanUnknown("api", "it has changes staged in Railway's dashboard that aren't deployed yet"));
        _log.Lines.ShouldContain(l => l.Contains("has staged changes that aren't deployed yet; apply refuses"));
    }

    [Fact]
    public async Task Plan_WithADeploymentInProgress_ShowsItAsUnknown()
    {
        await Apply();
        _api.SetStatus(_api.Latest["catalog"].DeploymentId!, "BUILDING");

        (await Plan()).Unknown.ShouldBe([new PlanUnknown("catalog", "a deployment is in progress (BUILDING)")]);
    }

    [Fact]
    public async Task Plan_FailsOnWhatRailwayRejects()
    {
        _api.PreviewDiagnostics.Add(new JsonObject
        {
            ["severity"] = "error", ["path"] = "resources.service.api.deploy", ["message"] = "Region nowhere-1 doesn't exist"
        });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan());

        ex.Message.ShouldContain("resources.service.api.deploy: Region nowhere-1 doesn't exist");
    }

    [Fact]
    public async Task Plan_WithoutOwnershipData_Refuses()
    {
        _api.Partials = null;

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Plan());

        ex.Message.ShouldContain("environment.iacPartials");
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_SendsThePreviewedChangeSet_AsTheDeployifyPartial_GuardedByTheEtag()
    {
        var results = await Apply();

        var (changeSet, etag) = _api.Applied.ShouldHaveSingleItem();
        etag.ShouldBe("etag-1");
        changeSet["partial"]!.GetValue<string>().ShouldBe("deployify");
        changeSet["changes"]!.AsArray().Count.ShouldBe(7);
        _api.Partials!.Keys.Order().ShouldBe(["database.cache", "database.pg", "service.api", "service.catalog", "service.orders"]);
        results.Select(r => (r.ServiceName, r.Success)).ShouldBe(
            [("catalog", true), ("api", true), ("orders", true), ("pg", true), ("cache", true)]);
        results.ShouldAllBe(r => r.DeploymentId != null);
    }

    [Fact]
    public async Task Apply_GeneratesADomain_ForThePublicService()
    {
        await Apply();

        _api.Domains.ShouldBe([(_api.Services.Single(s => s.Name == "api").Id, 8080)]);
        _log.Lines.ShouldContain("api is public at https://api-production.up.railway.app.");
    }

    [Fact]
    public async Task Apply_WithNothingToChange_SendsNothing()
    {
        await Apply();
        _api.Applied.Clear();
        _api.Domains.Clear();

        var results = await Apply();

        _api.Applied.ShouldBeEmpty();
        _api.Domains.ShouldBeEmpty();
        results.ShouldAllBe(r => r.Success);
    }

    [Fact]
    public async Task Apply_RefusesStagedChanges()
    {
        _api.Staged = new JsonObject { ["sharedVariables"] = new JsonObject() };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply());

        ex.Message.ShouldContain("has staged changes that aren't deployed yet");
        _api.Applied.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_RefusesAServiceItDoesntOwn()
    {
        _api.AddService("catalog", new JsonObject());

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply());

        ex.Message.ShouldContain("catalog: a service named catalog already exists in Railway and Deployify didn't create it");
        _api.Applied.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_WhenTheEnvironmentChangesAfterThePlan_SaysToRunItAgain()
    {
        _api.AfterPreview = () => _api.Etag = "etag-changed";

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply());

        ex.Message.ShouldStartWith("Railway rejected the change set: Environment config changed since the plan was made.");
        ex.Message.ShouldEndWith("run apply again.");
    }

    [Fact]
    public async Task Apply_ReportsFailedChanges()
    {
        _api.ApplyStatus = "failed";

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply());

        ex.Message.ShouldBe("Railway's apply ended as failed; these changes failed: Create service api.");
    }

    [Fact]
    public async Task Apply_TreatsStagedAsNotDeployed()
    {
        _api.ApplyStatus = "staged";

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Apply());

        ex.Message.ShouldStartWith("Railway staged the changes instead of deploying them (patch patch-1).");
    }

    [Fact]
    public async Task Apply_ReportsAFailedDeployment()
    {
        _api.DeploymentStatus = "CRASHED";

        var results = await Apply();

        results.ShouldAllBe(r => !r.Success);
        results.First().Error!.ShouldEndWith("ended as CRASHED. See the service's deployments in Railway.");
    }

    [Fact]
    public async Task Apply_LeavesWhatTheManifestNoLongerHas_ForPrune()
    {
        _api.AddService("legacy", new JsonObject(), owner: "deployify");

        await Apply();

        _api.Services.ShouldContain(s => s.Name == "legacy");
        _api.Partials!["service.legacy"].ShouldBe("deployify");
        _log.Lines.ShouldContain("legacy is Deployify's in Railway but no longer in the manifest; `deployify apply --prune` removes it.");
    }

    // ── Diff, explain, graph, publish ────────────────────────────────────────

    [Fact]
    public async Task Diff_ListsEachChangedField()
    {
        await Apply();
        _api.ServiceConfig("catalog")["source"]!["image"] = "ghcr.io/acme/catalog:2.0";
        _api.ServiceConfig("catalog")["variables"]!["DEBUG"] = new JsonObject { ["value"] = "1" };

        var diff = await Target().DiffAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), _dir.Path, Ct);

        diff.Where(d => d.ServiceName == "catalog").Select(d => (d.Kind, d.Field, d.OldValue)).ShouldBe([
            (DiffKind.Changed, "source", """{"image":"ghcr.io/acme/catalog:2.0","type":"image"}"""),
            (DiffKind.Changed, "variables.DEBUG", "1")
        ]);
    }

    [Fact]
    public async Task Explain_DescribesEachResource()
    {
        var explained = await Target().ExplainAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), Ct);

        explained.Single(e => e.Name == "api").AdditionalInfo["kind"].ShouldBe("service, public on a Railway domain (port 8080)");
        explained.Single(e => e.Name == "pg").AdditionalInfo["kind"].ShouldBe("Railway Postgres database");
        explained.Single(e => e.Name == "api").Env["API_KEY"].ShouldBe("****");
    }

    [Fact]
    public async Task Dependencies_FollowReferences()
    {
        var edges = await Target().GetDependenciesAsync(RailwayFixtures.ShopManifest(), RailwayFixtures.Config(), Ct);

        edges.Where(e => e.To == "api").Select(e => e.From).Order().ShouldBe(["cache", "catalog", "pg"]);
    }

    [Fact]
    public async Task Publish_NeedsARegistry()
    {
        var config = RailwayFixtures.Config();
        config.ContainerRegistry = null;

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target().PublishAsync(RailwayFixtures.ShopManifest(), config, _dir.Path, Ct));

        ex.Message.ShouldStartWith("Set ContainerRegistry to a registry Railway can pull from");
        await _publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!, default!, default!, Ct);
    }

    private sealed class RecordingLogger : ILogger<RailwayDeploymentTarget>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
