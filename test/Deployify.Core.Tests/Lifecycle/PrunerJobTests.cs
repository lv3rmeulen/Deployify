using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Lifecycle;
using Deployify.Core.Models;
using Deployify.Core.State;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Lifecycle;

/// <summary>
/// A run-once job is wanted, though not as a service. When a service becomes a job, its name stays in
/// the inventory and, on the Kubernetes targets, its namespace stays (the job runs there): every target's
/// job run removes the old service itself, so prune must leave the name alone.
/// </summary>
public sealed class PrunerJobTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("deployify-prune-jobs-").FullName;
    private readonly StateSession _state;

    public PrunerJobTests() => _state = new StateSession(_dir, "dev", config: null);

    public async ValueTask DisposeAsync()
    {
        await _state.DisposeAsync();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>api and web run as services, migrations as a run-once job.</summary>
    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new() { Type = "project.v0", Path = "/src/Api/Api.csproj" },
            ["web"] = new() { Type = "project.v0", Path = "/src/Web/Web.csproj" },
            ["migrations"] = new()
            {
                Type = "project.v0", Path = "/src/Migrations/Migrations.csproj",
                Annotations = new Dictionary<string, string> { [JobAnnotations.Job] = "true" }
            }
        }
    };

    /// <summary>A target whose services are api and web, managing <paramref name="managed"/>, all in the inventory.</summary>
    private async Task<(IDeploymentTarget Target, IResourceLifecycle Lifecycle)> TargetAsync(params string[] managed)
    {
        var target = Substitute.For<IDeploymentTarget, IResourceLifecycle>();
        target.DisplayName.Returns("Fake");
        target.ExplainAsync(default!, default!, default).ReturnsForAnyArgs(
            [new ServiceExplanation { Name = "api" }, new ServiceExplanation { Name = "web" }]);
        var lifecycle = (IResourceLifecycle)target;
        lifecycle.ListManagedAsync(default!, Ct).ReturnsForAnyArgs([.. managed.Select(m => new ManagedService(m))]);
        await _state.Inventory.UpdateAsync(i =>
        {
            foreach (var m in managed)
            {
                i.Upsert(m, [], DateTimeOffset.UtcNow);
            }
        }, Ct);
        return (target, lifecycle);
    }

    private Task<PruneOutcome> PruneAsync(IDeploymentTarget target) => Pruner.RunAsync(new PruneRequest
    {
        Target = target,
        Manifest = Manifest(),
        Config = new EnvironmentConfig(),
        EnvironmentName = "dev",
        State = _state,
        Plan = new PlanResult(),
        Force = true
    }, Ct);

    [Fact]
    public async Task AServiceThatBecameAJob_IsNotPruned()
    {
        // migrations ran as a service before: it is in the inventory and the target still lists it.
        var (target, lifecycle) = await TargetAsync("api", "web", "migrations", "old");

        var outcome = await PruneAsync(target);

        outcome.Status.ShouldBe(PruneStatus.Pruned);
        await lifecycle.Received(1).DeleteServiceAsync(Arg.Any<EnvironmentConfig>(), "old", Arg.Any<DeleteOptions>(), Arg.Any<CancellationToken>());
        await lifecycle.DidNotReceive().DeleteServiceAsync(Arg.Any<EnvironmentConfig>(), "migrations", Arg.Any<DeleteOptions>(), Arg.Any<CancellationToken>());
        outcome.Plan!.ToDelete.ShouldNotContain("migrations");
    }

    [Fact]
    public async Task AJobThatWasNeverAService_IsNoCandidate_EvenOutsideTheInventory()
    {
        // The job's namespace on Kubernetes: listed by the target, never recorded as a service.
        var (target, _) = await TargetAsync("api", "web");
        ((IResourceLifecycle)target).ListManagedAsync(default!, Ct).ReturnsForAnyArgs(
            [new ManagedService("api"), new ManagedService("web"), new ManagedService("migrations")]);

        var outcome = await PruneAsync(target);

        outcome.Status.ShouldBe(PruneStatus.NothingToPrune);
        outcome.Plan!.NotInState.ShouldNotContain("migrations");
    }
}
