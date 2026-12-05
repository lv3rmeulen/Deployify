using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.State;
using Deployify.Core.Drift;
using Deployify.Core.Models;
using Deployify.Core.State;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

/// <summary>The snapshot reads what the CLI writes: locks, the deployed baseline, the history, drift results.</summary>
public sealed class SnapshotReaderTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly ControlPlaneFixture _f = new();
    private readonly DriftReports _drift = new();
    private readonly SnapshotReader _reader;

    public SnapshotReaderTests()
        => _reader = new SnapshotReader(_f.Catalog, _drift, Microsoft.Extensions.Options.Options.Create(_f.Options), _f.Time,
            NullLogger<SnapshotReader>.Instance);

    public void Dispose() => _f.Dispose();

    private async Task<StateSession> OpenAsync(string env) => _f.Catalog.Open(await _f.EnvironmentAsync(env));

    private ReleaseRecord Release(ReleaseKind kind, TimeSpan ago, ReleaseOutcome outcome = ReleaseOutcome.Succeeded, string? version = "2.4.0") => new()
    {
        Id = ReleaseLog.NewId(),
        Kind = kind,
        Environment = "prod",
        At = _f.Time.Now - ago,
        Outcome = outcome,
        Tag = "5d07be1",
        Version = version,
        Images = [new ReleaseImage("api", "ghcr.io/acme/api", "5d07be1", "sha256:" + new string('a', 64))]
    };

    [Fact]
    public async Task Environments_come_in_promotion_order_without_abstract_ones()
    {
        var snapshot = await _reader.ReadAsync(Ct);

        snapshot.Error.ShouldBeNull();
        snapshot.Environments.Select(e => e.Name).ShouldBe(["dev", "staging", "prod"]);
        snapshot.Environments.Select(e => e.Target).ShouldBe(["Compose", "Kubernetes", "Kubernetes"]);
        snapshot.Environments[2].RequiredApprovals.ShouldBe(1);
        snapshot.Environments[2].PromoteFrom.ShouldBe("staging");
    }

    [Fact]
    public async Task Reads_the_deploy_the_lock_the_history_and_drift()
    {
        await using (var state = await OpenAsync("prod"))
        {
            var deploy = Release(ReleaseKind.Deploy, TimeSpan.FromHours(2));
            await ReleaseLog.AppendAsync(state, Release(ReleaseKind.Deploy, TimeSpan.FromDays(3), ReleaseOutcome.RolledBack), ct: Ct);
            await ReleaseLog.AppendAsync(state, Release(ReleaseKind.Deploy, TimeSpan.FromDays(10), ReleaseOutcome.Failed), ct: Ct);
            await ReleaseLog.AppendAsync(state, deploy, ct: Ct);
            await DeployedBaselineStore.SaveAsync(state, new DeployedBaseline
            {
                Environment = "prod",
                At = deploy.At,
                Target = "Kubernetes",
                ReleaseId = deploy.Id,
                Tag = deploy.Tag,
                Version = deploy.Version,
                Actor = "jan",
                Images = deploy.Images,
                Config = new JsonObject(),
                Manifest = new JsonObject()
            }, null, Ct);
            await DriftStatusStore.WriteAsync(state, new DriftStatusRecord
            {
                Status = DriftStatus.Drifted,
                Since = _f.Time.Now.AddHours(-1),
                CheckedAt = _f.Time.Now.AddMinutes(-5)
            }, Ct);
            await StateLease.AcquireAsync(state.Backend, state.LockKey, "prod", "apply", TimeSpan.FromMinutes(5), TimeSpan.Zero,
                autoRenew: false, time: _f.Time, ct: Ct);
        }

        var prod = (await _reader.ReadAsync(Ct)).Environments.Single(e => e.Name == "prod");

        prod.Error.ShouldBeNull();
        prod.Deployed!.Version.ShouldBe("2.4.0");
        prod.Deployed.Label.ShouldBe("2.4.0");
        prod.Deployed.Images.ShouldHaveSingleItem().Service.ShouldBe("api");
        prod.LastRelease!.Kind.ShouldBe("Deploy");
        prod.FailedLast7Days.ShouldBe(1); // the failure 10 days ago is too old
        prod.Lock!.Operation.ShouldBe("apply");
        prod.Drift!.Status.ShouldBe("Drifted");
        prod.Drift.AlertCount.ShouldBe(1); // drifted, details unknown
    }

    [Fact]
    public async Task The_control_planes_own_newer_drift_check_adds_what_drifted()
    {
        _drift.Set([new DriftReport("prod", "Drifted", _f.Time.Now,
            [new DriftEntryView("worker", "Changed", "replicas", "1", "2"), new DriftEntryView("api", "Missing", null, null, null)], null)], _f.Time.Now);

        var snapshot = await _reader.ReadAsync(Ct);
        var prod = snapshot.Environments.Single(e => e.Name == "prod");

        prod.Drift!.Entries.Count.ShouldBe(2);
        prod.Drift.AlertCount.ShouldBe(2);
        snapshot.DriftAlertCount.ShouldBe(2);
        snapshot.DriftCheckedAt.ShouldBe(_f.Time.Now);
    }

    [Fact]
    public void A_newer_recorded_status_wins_over_an_older_own_check()
    {
        var recorded = new DriftStatusRecord { Status = DriftStatus.InSync, Since = _f.Time.Now, CheckedAt = _f.Time.Now };
        var older = new DriftReport("prod", "Drifted", _f.Time.Now.AddHours(-1), [new DriftEntryView("api", "Missing", null, null, null)], null);

        SnapshotReader.Merge(recorded, older)!.Status.ShouldBe("InSync");
        SnapshotReader.Merge(null, older)!.Status.ShouldBe("Drifted");
        SnapshotReader.Merge(null, null).ShouldBeNull();
    }

    [Fact]
    public async Task Unchanged_state_gives_an_equal_snapshot()
    {
        var first = await _reader.ReadAsync(Ct);
        _f.Time.Now += TimeSpan.FromSeconds(15);
        var second = await _reader.ReadAsync(Ct);

        second.SameAs(first).ShouldBeTrue();

        await using (var state = await OpenAsync("staging"))
        {
            await ReleaseLog.AppendAsync(state, Release(ReleaseKind.Promote, TimeSpan.Zero) with { Environment = "staging" }, ct: Ct);
        }

        (await _reader.ReadAsync(Ct)).SameAs(second).ShouldBeFalse();
    }

    [Fact]
    public async Task A_missing_state_file_is_reported_not_thrown()
    {
        System.IO.File.Delete(System.IO.Path.Combine(_f.Directory, "deployify-state.json"));
        var reader = new SnapshotReader(
            new EnvironmentCatalog(Microsoft.Extensions.Options.Options.Create(_f.Options), NullLogger<EnvironmentCatalog>.Instance),
            _drift, Microsoft.Extensions.Options.Options.Create(_f.Options), _f.Time, NullLogger<SnapshotReader>.Instance);

        (await reader.ReadAsync(Ct)).Error!.ShouldContain("deployify-state.json");
    }
}
