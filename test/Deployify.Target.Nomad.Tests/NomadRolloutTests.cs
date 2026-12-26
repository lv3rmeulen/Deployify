using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

public sealed class NomadRolloutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NomadJobInfo Running(long version) => new(version, "running", Stop: false);

    private static NomadDeploymentInfo Deployment(long version, string status, string? why = null,
        int desired = 2, int healthy = 0, int unhealthy = 0)
        => new(version, status, why, desired, healthy, unhealthy, CreateIndex: version * 10);

    // ── Health evaluation ────────────────────────────────────────────────────

    [Fact]
    public void Successful_IsHealthy()
    {
        var obs = NomadRollout.Evaluate(Running(5), [Deployment(5, "successful", healthy: 2)], 5, autoRevert: true);

        obs.State.ShouldBe(HealthState.Healthy);
        obs.Detail.ShouldBe("2/2 allocation(s) healthy");
    }

    [Fact]
    public void Running_IsProgressing_WithCounts()
    {
        var obs = NomadRollout.Evaluate(Running(5),
            [Deployment(5, "running", healthy: 1, unhealthy: 1), Deployment(4, "successful")], 5, autoRevert: true);

        obs.State.ShouldBe(HealthState.Progressing);
        obs.Detail.ShouldBe("1/2 allocation(s) healthy, 1 unhealthy");
    }

    [Fact]
    public void Failed_WithoutAutoRevert_IsFailed()
    {
        var obs = NomadRollout.Evaluate(Running(5),
            [Deployment(5, "failed", "Failed due to unhealthy allocations")], 5, autoRevert: false);

        obs.State.ShouldBe(HealthState.Failed);
        obs.Detail.ShouldBe("Failed due to unhealthy allocations");
    }

    [Fact]
    public void Failed_AndRevertedByNomad_ReportsTheNewVersion()
    {
        var obs = NomadRollout.Evaluate(Running(6),
            [
                Deployment(6, "running"),
                Deployment(5, "failed", "Failed due to unhealthy allocations - rolling back to job version 4")
            ], 5, autoRevert: true);

        obs.State.ShouldBe(HealthState.RevertedByPlatform);
        obs.Revision.ShouldBe("6");
    }

    [Fact]
    public void Failed_RevertNotRegisteredYet_IsStillProgressing()
    {
        var obs = NomadRollout.Evaluate(Running(5),
            [Deployment(5, "failed", "Failed due to unhealthy allocations - rolling back to job version 4")], 5,
            autoRevert: true);

        obs.State.ShouldBe(HealthState.Progressing);
    }

    [Theory]
    [InlineData("Failed due to unhealthy allocations - not rolling back to stable job version 4 as current job has same specification")]
    [InlineData("Failed due to progress deadline - no stable job version to auto revert to")]
    public void Failed_AndNomadDoesntRevert_IsFailed_NotWaitedFor(string why)
    {
        var obs = NomadRollout.Evaluate(Running(5), [Deployment(5, "failed", why)], 5, autoRevert: true);

        obs.State.ShouldBe(HealthState.Failed);
        obs.Detail.ShouldBe(why);
    }

    [Fact]
    public void NoDeploymentForTheVersion_WaitsForIt()
        => NomadRollout.Evaluate(Running(5), [Deployment(4, "successful")], 5, autoRevert: true)
            .State.ShouldBe(HealthState.Progressing);

    [Fact]
    public void ReplacedByANewerVersion_IsFailed()
        => NomadRollout.Evaluate(Running(7), [Deployment(7, "running")], 5, autoRevert: true)
            .State.ShouldBe(HealthState.Failed);

    [Fact]
    public void JobWithoutDeployments_RunningAtThatVersion_IsHealthy()
        => NomadRollout.Evaluate(Running(5), [], 5, autoRevert: true).State.ShouldBe(HealthState.Healthy);

    [Theory]
    [InlineData("dead")] // nothing runs
    [InlineData("running")] // the old allocations are still stopping
    [InlineData("pending")]
    public void CountZero_IsHealthy_WithoutADeployment(string status)
    {
        var job = new NomadJobInfo(5, status, Stop: false) { Count = 0 };

        NomadRollout.Evaluate(job, [], 5, autoRevert: true).State.ShouldBe(HealthState.Healthy);
        NomadRollout.Evaluate(job, [Deployment(4, "successful")], 5, autoRevert: true).State.ShouldBe(HealthState.Healthy);
        NomadRollout.EvaluateCanaries(job, [Deployment(4, "successful")], 5, autoRevert: true).State.ShouldBe(HealthState.Healthy);

        NomadRollout.Evaluate(job, [], 6, autoRevert: true).State.ShouldBe(HealthState.Progressing); // not registered yet
        NomadRollout.Evaluate(job with { Stop = true }, [], 5, autoRevert: true).State.ShouldBe(HealthState.Failed);
    }

    [Fact]
    public async Task CountZero_IsReadFromTheJob()
    {
        using var nomad = new FakeNomadApi { JobExists = true, JobVersion = 5 };
        nomad.SubmittedJob = """{"ID":"api","TaskGroups":[{"Name":"api","Count":0}]}""";
        using var client = Client(nomad);

        (await NomadRollout.ObserveAsync(client, "api", "5", autoRevert: true, Ct)).State.ShouldBe(HealthState.Healthy);
    }

    [Theory]
    [InlineData(0, false, true, true)]
    [InlineData(0, true, true, false)] // already is
    [InlineData(0, false, false, false)] // Nomad won't revert
    [InlineData(1, false, true, false)] // only Nomad knows whether it was healthy
    public async Task ReplacingAVersionScaledToZero_MarksItStable_SoNomadRevertsToIt(int count, bool stable, bool autoRevert, bool marks)
    {
        using var nomad = new FakeNomadApi { JobExists = true, JobVersion = 5 };
        nomad.SubmittedJob = $$"""
            { "ID": "api", "Stable": {{(stable ? "true" : "false")}}, "Meta": { "{{NomadClient.ManagedMetaKey}}": "true" },
              "TaskGroups": [ { "Name": "api", "Count": {{count}} } ] }
            """;
        using var client = Client(nomad);
        var next = System.Text.Json.Nodes.JsonNode.Parse(
            $$"""{ "ID": "api", "TaskGroups": [ { "Name": "api", "Count": 2, "Update": { "AutoRevert": {{(autoRevert ? "true" : "false")}} } } ] }""")!;

        await client.SubmitJobAsync(next.AsObject(), Ct); // the fake answers 404 to the mark, which must not stop the deploy

        var posts = nomad.Requests.Where(r => r.Method == "POST").ToList();
        posts.Select(p => p.Path).ShouldBe(marks ? ["/v1/job/api/stable", "/v1/jobs"] : ["/v1/jobs"]);
        if (marks)
        {
            var body = JsonDocument.Parse(posts[0].Body).RootElement;
            Prop(body, "JobID").GetString().ShouldBe("api");
            Prop(body, "JobVersion").GetInt64().ShouldBe(5);
            Prop(body, "Stable").GetBoolean().ShouldBeTrue();
        }
    }

    [Fact]
    public void Failed_AndRevertedByNomadToCountZero_IsReverted_WithoutADeployment()
    {
        var failed = new NomadDeploymentInfo(5, "failed", "Failed due to progress deadline - rolling back to job version 4", 2, 0, 1, 50);
        var job = new NomadJobInfo(6, "dead", Stop: false) { Count = 0 };

        var obs = NomadRollout.Evaluate(job, [failed], 5, autoRevert: true);

        obs.State.ShouldBe(HealthState.RevertedByPlatform);
        obs.Revision.ShouldBe("6");
        NomadRollout.Evaluate(job, [failed], 6, autoRevert: true).State.ShouldBe(HealthState.Healthy);
        // Someone else scaled it to 0 after the failure.
        NomadRollout.Evaluate(job, [failed with { StatusDescription = "Failed due to progress deadline" }], 5, autoRevert: true)
            .State.ShouldBe(HealthState.Failed);
    }

    [Theory]
    [InlineData(0, 2, "scaled to 0")]
    [InlineData(2, 0, "scaled up from 0")]
    [InlineData(2, 1, null)]
    public async Task AServiceScaledToOrFromZero_HasNoUseForCanaries(int count, int running, string? reason)
    {
        using var nomad = new FakeNomadApi { JobExists = true, JobVersion = 5 };
        nomad.SubmittedJob = $$"""{ "ID": "api", "TaskGroups": [ { "Name": "api", "Count": {{running}} } ] }""";
        var target = new NomadDeploymentTarget(new JobGenerator(NullLogger<JobGenerator>.Instance),
            NSubstitute.Substitute.For<IPublisher>(), NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);
        var config = Fixtures.NomadConfig(nomad.Address);
        config.ServiceOverrides["api"] = new Deployify.Core.Models.ServiceOverride { Count = count };

        (await target.GetDirectDeployReasonAsync(Fixtures.SingleService("api"), config, "api", Ct)).ShouldBe(reason);
    }

    [Fact]
    public void StoppedOrMissingJob_IsFailed()
    {
        NomadRollout.Evaluate(null, [], 5, autoRevert: true).State.ShouldBe(HealthState.Failed);
        NomadRollout.Evaluate(new NomadJobInfo(5, "dead", Stop: true), [], 5, autoRevert: true)
            .State.ShouldBe(HealthState.Failed);
    }

    // ── Against a fake Nomad API ─────────────────────────────────────────────

    [Fact]
    public async Task CaptureThenRestore_RevertsJob_AndPutsOldSecretsBackFirst()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4, Variable = new() { ["DB"] = "old" } };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);

        var snapshot = await rollout.CaptureAsync(client, "default", "api", Ct);
        nomad.JobVersion = 5;                           // the rollout deployed version 5 …
        nomad.Variable = new() { ["DB"] = "new" };      // … with new secrets

        var waitFor = await rollout.RestoreAsync(client, "default", snapshot, Ct);

        snapshot.Revision.ShouldBe("4");
        waitFor.ShouldBe("6");                          // the revert registered version 6
        nomad.Variable!["DB"].ShouldBe("old");
        var revert = nomad.Requests.Single(r => r.Path == "/v1/job/api/revert");
        Prop(JsonDocument.Parse(revert.Body).RootElement, "JobVersion").GetInt64().ShouldBe(4);
        nomad.Requests.FindIndex(r => r.Method == "PUT" && r.Path == "/v1/var/nomad/jobs/api")
            .ShouldBeLessThan(nomad.Requests.FindIndex(r => r.Path == "/v1/job/api/revert"));
    }

    /// <summary>
    /// The deployments after version 5 failed and Nomad went back to version <paramref name="to"/>, as version 6,
    /// which uses canaries: <paramref name="healthy"/> of its 2 are healthy.
    /// </summary>
    private static string RolledBackByNomad(int to, int healthy) => $$"""
        [
          { "ID": "d-6", "JobVersion": 6, "Status": "running", "StatusDescription": "Deployment is running but requires manual promotion", "CreateIndex": 60,
            "TaskGroups": { "api": { "DesiredTotal": 4, "DesiredCanaries": 2, "HealthyAllocs": {{healthy}}, "Promoted": false } } },
          { "ID": "d-5", "JobVersion": 5, "Status": "failed", "StatusDescription": "Failed due to unhealthy allocations - rolling back to job version {{to}}", "CreateIndex": 50,
            "TaskGroups": { "api": { "DesiredTotal": 4, "DesiredCanaries": 1, "HealthyAllocs": 2, "UnhealthyAllocs": 1, "Promoted": true } } }
        ]
        """;

    [Fact]
    public async Task Restore_LeavesNomadsOwnRollbackToFinish_AndPromotesIt()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4 };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);
        var snapshot = await rollout.CaptureAsync(client, "default", "api", Ct);

        // Version 5 was promoted, then failed; Nomad reverted it to version 4, as version 6.
        nomad.JobVersion = 6;
        nomad.Deployments = RolledBackByNomad(to: 4, healthy: 1);
        var waitFor = await rollout.RestoreAsync(client, "default", snapshot, Ct);
        await rollout.ObserveAsync(client, "default", "api", waitFor!, autoRevert: true, Ct);

        waitFor.ShouldBe("6");
        nomad.Requests.ShouldNotContain(r => r.Method == "POST"); // not failed, not reverted again, not promoted yet

        nomad.Deployments = RolledBackByNomad(to: 4, healthy: 2);
        await rollout.ObserveAsync(client, "default", "api", waitFor!, autoRevert: true, Ct);

        nomad.Requests.Single(r => r.Method == "POST").Path.ShouldBe("/v1/deployment/promote/d-6");
    }

    [Fact]
    public async Task Restore_StopsARollbackOfNomads_ToAnotherVersion()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4 };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);
        var snapshot = await rollout.CaptureAsync(client, "default", "api", Ct);

        nomad.JobVersion = 6;
        nomad.Deployments = RolledBackByNomad(to: 3, healthy: 1);
        var waitFor = await rollout.RestoreAsync(client, "default", snapshot, Ct);

        waitFor.ShouldBe("7");
        nomad.Requests.Where(r => r.Method == "POST").Select(r => r.Path)
            .ShouldBe(["/v1/deployment/fail/d-6", "/v1/job/api/revert"]);
    }

    [Theory]
    [InlineData("Failed due to unhealthy allocations - rolling back to job version 4", true)]
    [InlineData("Failed due to unhealthy allocations - no stable job version to auto revert to", false)] // version 6 is someone else's
    public async Task Observe_PromotesTheVersionNomadWentBackTo_ButNoOtherOne(string why, bool promotes)
    {
        using var nomad = new FakeNomadApi { JobVersion = 6 };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);
        nomad.Deployments = RolledBackByNomad(to: 4, healthy: 2)
            .Replace("Failed due to unhealthy allocations - rolling back to job version 4", why);

        var reverted = await rollout.ObserveAsync(client, "default", "api", "5", autoRevert: true, Ct);
        await rollout.ObserveAsync(client, "default", "api", "6", autoRevert: true, Ct);

        reverted.State.ShouldBe(HealthState.RevertedByPlatform);
        nomad.Requests.Count(r => r.Path == "/v1/deployment/promote/d-6").ShouldBe(promotes ? 1 : 0);
    }

    [Fact]
    public async Task Restore_UnchangedJob_DoesNotRevert_OrRewriteSecrets()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4, Variable = new() { ["DB"] = "same" } };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);

        var snapshot = await rollout.CaptureAsync(client, "default", "api", Ct);
        var waitFor = await rollout.RestoreAsync(client, "default", snapshot, Ct);

        waitFor.ShouldBe("4");
        nomad.Requests.ShouldNotContain(r => r.Path == "/v1/job/api/revert");
        nomad.Requests.ShouldNotContain(r => r.Method == "PUT" && r.Path == "/v1/var/nomad/jobs/api");
    }

    [Fact]
    public async Task Capture_KeepsACopyOfTheSecretsInNomad_WhichALaterRollbackRestores()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4, Variable = new() { ["DB"] = "old" } };
        using var client = Client(nomad);

        var snapshot = await new NomadRollout(NullLogger.Instance).CaptureAsync(client, "default", "api", Ct);
        nomad.JobVersion = 5;
        nomad.Variable = new() { ["DB"] = "new" };

        // A new instance has nothing in memory, like `deployify rollback` in a later process.
        var waitFor = await new NomadRollout(NullLogger.Instance).RestoreAsync(client, "default", snapshot, Ct);

        snapshot.Data["secretsBackup"].ShouldBe("deployify/rollback/api/v4");
        nomad.Vars["deployify/rollback/api/v4"]["DB"].ShouldBe("old");
        nomad.Variable!["DB"].ShouldBe("old");
        waitFor.ShouldBe("6");
    }

    [Fact]
    public async Task Capture_KeepsOnlyTheNewestBackups()
    {
        using var nomad = new FakeNomadApi { JobVersion = 7, Variable = new() { ["DB"] = "x" } };
        for (var v = 1; v <= 6; v++)
        {
            nomad.Vars[$"deployify/rollback/api/v{v}"] = new() { ["DB"] = $"v{v}" };
            nomad.ModifyIndex[$"deployify/rollback/api/v{v}"] = v;
        }

        using var client = Client(nomad);
        await new NomadRollout(NullLogger.Instance).CaptureAsync(client, "default", "api", Ct);

        nomad.Vars.Keys.Where(k => k.StartsWith("deployify/rollback/api/")).Order().ToList()
            .ShouldBe(["deployify/rollback/api/v3", "deployify/rollback/api/v4", "deployify/rollback/api/v5",
                "deployify/rollback/api/v6", "deployify/rollback/api/v7"]);
    }

    [Fact]
    public async Task Capture_OfAJobThatWasCreatedAgain_KeepsItsCopies_NotTheOldJobs()
    {
        // The job was purged and created again: Nomad counts its versions from 0, and the old job's copies are still there.
        using var nomad = new FakeNomadApi { JobVersion = 0, Variable = new() { ["DB"] = "x" } };
        for (var v = 7; v <= 11; v++)
        {
            nomad.Vars[$"deployify/rollback/api/v{v}"] = new() { ["DB"] = $"v{v}" };
            nomad.ModifyIndex[$"deployify/rollback/api/v{v}"] = v;
        }

        using var client = Client(nomad);
        for (; nomad.JobVersion <= 2; nomad.JobVersion++)
        {
            var snapshot = await new NomadRollout(NullLogger.Instance).CaptureAsync(client, "default", "api", Ct);
            nomad.Vars.Keys.ShouldContain(snapshot.Data["secretsBackup"]);
        }

        nomad.Vars.Keys.Where(k => k.StartsWith("deployify/rollback/api/")).Order(StringComparer.Ordinal).ToList()
            .ShouldBe(["deployify/rollback/api/v0", "deployify/rollback/api/v1", "deployify/rollback/api/v10",
                "deployify/rollback/api/v11", "deployify/rollback/api/v2"]);
    }

    [Fact]
    public async Task LaterRollback_OfAJobThatHadNoSecrets_RemovesThem()
    {
        using var nomad = new FakeNomadApi { JobVersion = 4 };
        using var client = Client(nomad);
        var snapshot = await new NomadRollout(NullLogger.Instance).CaptureAsync(client, "default", "api", Ct);
        nomad.JobVersion = 5;
        nomad.Variable = new() { ["DB"] = "new" };

        await new NomadRollout(NullLogger.Instance).RestoreAsync(client, "default", snapshot, Ct);

        snapshot.Data["secretsBefore"].ShouldBe("none");
        nomad.Variable.ShouldBeNull();
    }

    [Fact]
    public async Task Restore_NewJob_StopsIt_AndRemovesItsSecrets()
    {
        using var nomad = new FakeNomadApi { JobExists = false };
        using var client = Client(nomad);
        var rollout = new NomadRollout(NullLogger.Instance);

        var snapshot = await rollout.CaptureAsync(client, "default", "api", Ct);
        nomad.JobExists = true;
        nomad.Variable = new() { ["DB"] = "new" };

        var waitFor = await rollout.RestoreAsync(client, "default", snapshot, Ct);

        snapshot.Existed.ShouldBeFalse();
        waitFor.ShouldBeNull();
        nomad.Requests.ShouldContain(r => r.Method == "DELETE" && r.Path == "/v1/job/api");
        nomad.Variable.ShouldBeNull();
    }

    [Fact]
    public async Task GeneratedJob_HasAutoRevert_ByDefault()
    {
        using var dir = new TempDir();
        var target = new NomadDeploymentTarget(new JobGenerator(NullLogger<JobGenerator>.Instance),
            Substitute.For<IPublisher>(), NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);

        var paths = await target.GenerateAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(), dir.Path, Ct);

        ((bool?)(await Deployify.Tests.Shared.NomadJobJson.ReadAsync(paths.Single())).Group["Update"]!["AutoRevert"]).ShouldBe(true);
        (await target.HasNativeRollbackAsync(Fixtures.NomadConfig(), Ct)).ShouldBeTrue();
    }

    // ── Secrets per job version ──────────────────────────────────────────────

    [Fact]
    public async Task NewSecrets_DontReachTheRunningVersion_AndAnAutoRevertFindsTheOldOnes()
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomadApi { JobExists = false };
        using var client = Client(nomad);
        var path = await SecretJobFileAsync(dir.Path);

        // Version 0 runs with the old password.
        var r1 = await NomadSecretRevisions.StageAsync(client, "api", new Dictionary<string, string> { ["DB"] = "old" }, Ct);
        await client.SubmitJobAsync(path, r1, Ct);

        // Apply with a new password: written next to the old one, which the running version keeps reading.
        var r2 = await NomadSecretRevisions.StageAsync(client, "api", new Dictionary<string, string> { ["DB"] = "new" }, Ct);
        await client.SubmitJobAsync(path, r2, Ct);

        r1.ShouldBe("r1");
        r2.ShouldBe("r2");
        nomad.Variable.ShouldBe(new Dictionary<string, string> { ["r1__DB"] = "old", ["r2__DB"] = "new" }, ignoreOrder: true);
        NomadSecretRevisions.ReferencedBy(nomad.Specs[0]).ShouldBe([1]);
        NomadSecretRevisions.ReferencedBy(nomad.Specs[1]).ShouldBe([2]);

        // Nomad's auto_revert registers version 0's spec again, which still finds the old password.
        await client.RevertJobAsync("api", 0, Ct);
        NomadSecretRevisions.ReferencedBy(nomad.SubmittedJob).ShouldBe([1]);
        nomad.Variable!["r1__DB"].ShouldBe("old");
    }

    [Fact]
    public async Task AfterNomadsAutoRevert_TheRevertedVersionReadsItsOldSecrets_AndLaterAppliesKeepThem()
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomadApi { JobExists = false };
        using var client = Client(nomad);
        var path = await SecretJobFileAsync(dir.Path);
        var oldSecrets = new Dictionary<string, string> { ["DB"] = "old" };
        var newSecrets = new Dictionary<string, string> { ["DB"] = "new" };

        // Version 0 is healthy with the old password; version 1 brings a new one and fails.
        await client.SubmitJobAsync(path, await NomadSecretRevisions.StageAsync(client, "api", oldSecrets, Ct), Ct);
        await client.SubmitJobAsync(path, await NomadSecretRevisions.StageAsync(client, "api", newSecrets, Ct), Ct);

        // Nomad's auto_revert registers version 0's spec again, as version 2, and says so on version 1's deployment.
        await client.RevertJobAsync("api", 0, Ct);
        nomad.Deployments = """
            [
              { "ID": "d2", "JobVersion": 2, "Status": "successful", "CreateIndex": 30,
                "TaskGroups": { "api": { "DesiredTotal": 1, "HealthyAllocs": 1 } } },
              { "ID": "d1", "JobVersion": 1, "Status": "failed", "CreateIndex": 20,
                "StatusDescription": "Failed due to unhealthy allocations - rolling back to job version 0",
                "TaskGroups": { "api": { "DesiredTotal": 1, "UnhealthyAllocs": 1 } } }
            ]
            """;

        // The rollout sees the revert, so it reverts nothing itself and leaves the secrets as they are.
        var seen = await new NomadRollout(NullLogger.Instance).ObserveAsync(client, "default", "api", "1", autoRevert: true, Ct);
        seen.State.ShouldBe(HealthState.RevertedByPlatform);
        seen.Revision.ShouldBe("2");
        NomadSecretRevisions.ReferencedBy(nomad.SubmittedJob).ShouldBe([1]);
        nomad.Variable!["r1__DB"].ShouldBe("old");

        // The next apply with the same new password reuses its revision, and writes nothing.
        var puts = nomad.Requests.Count(r => r.Method == "PUT");
        (await NomadSecretRevisions.StageAsync(client, "api", newSecrets, Ct)).ShouldBe("r2");
        nomad.Requests.Count(r => r.Method == "PUT").ShouldBe(puts);

        // However many applies follow, the reverted version's secrets stay while it is the one registered.
        for (var n = 3; n <= 9; n++)
        {
            await NomadSecretRevisions.StageAsync(client, "api", new Dictionary<string, string> { ["DB"] = $"v{n}" }, Ct);
        }

        nomad.Variable!["r1__DB"].ShouldBe("old");
    }

    [Fact]
    public async Task Apply_WithUnchangedSecrets_DoesNotRewriteTheVariable()
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomadApi { JobExists = false, Variable = new() { ["r3__DB"] = "same" } };
        using var client = Client(nomad);

        var revision = await NomadSecretRevisions.StageAsync(client, "api", new Dictionary<string, string> { ["DB"] = "same" }, Ct);

        revision.ShouldBe("r3");
        nomad.Requests.ShouldNotContain(r => r.Method == "PUT");
    }

    [Fact]
    public async Task Plan_SeesChangedSecrets_AsANewRevision_WithoutWritingThem()
    {
        using var nomad = new FakeNomadApi { Variable = new() { ["r1__DB"] = "old" } };
        using var client = Client(nomad);

        (await NomadSecretRevisions.PeekAsync(client, "api", new Dictionary<string, string> { ["DB"] = "new" }, Ct)).ShouldBe("r2");
        (await NomadSecretRevisions.PeekAsync(client, "api", new Dictionary<string, string> { ["DB"] = "old" }, Ct)).ShouldBe("r1");
        nomad.Requests.ShouldNotContain(r => r.Method == "PUT");
    }

    [Fact]
    public async Task Staging_KeepsTheRevisionTheRegisteredVersionReads()
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomadApi { JobExists = false };
        using var client = Client(nomad);
        var path = await SecretJobFileAsync(dir.Path);
        await client.SubmitJobAsync(path, await NomadSecretRevisions.StageAsync(client, "api",
            new Dictionary<string, string> { ["DB"] = "v1" }, Ct), Ct);

        // Six more sets of secrets whose rollouts never replaced version 0.
        for (var n = 2; n <= 7; n++)
        {
            await NomadSecretRevisions.StageAsync(client, "api", new Dictionary<string, string> { ["DB"] = $"v{n}" }, Ct);
        }

        nomad.Variable!["r1__DB"].ShouldBe("v1");
        nomad.Variable.Keys.ShouldNotContain("r2__DB");
    }

    [Fact]
    public async Task Submit_WithoutARevision_OfAJobThatReadsSecrets_IsRefused()
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomadApi();
        using var client = Client(nomad);
        var path = await SecretJobFileAsync(dir.Path);

        await Should.ThrowAsync<InvalidOperationException>(() => client.SubmitJobAsync(path, null, Ct));
        await Should.ThrowAsync<InvalidOperationException>(() => client.PlanJobAsync(path, null, Ct));
        nomad.Requests.ShouldNotContain(r => r.Method == "POST");
    }

    /// <summary>A job file for "api" whose template reads DB from the job's secrets.</summary>
    private static Task<string> SecretJobFileAsync(string dir)
        => Api.NomadJobFile.WriteAsync(new Api.NomadApiJob
        {
            Id = "api",
            Name = "api",
            Namespace = "default",
            Datacenters = ["dc1"],
            Meta = new Dictionary<string, string> { [NomadClient.ManagedMetaKey] = "true" },
            TaskGroups =
            [
                new Api.NomadTaskGroup
                {
                    Name = "api",
                    Count = 1,
                    Tasks =
                    [
                        new Api.NomadTask
                        {
                            Name = "api",
                            Driver = "docker",
                            Config = new Dictionary<string, object> { ["image"] = "api:1" },
                            Templates = [NomadVariables.Template("api", ["DB"])],
                            Resources = new Api.NomadResources { Cpu = 100, MemoryMB = 64 }
                        }
                    ]
                }
            ]
        }, dir, Ct);

    /// <summary>Nomad matches JSON field names case-insensitively, and the client sends camelCase.</summary>
    private static JsonElement Prop(JsonElement e, string name)
        => e.EnumerateObject().First(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static NomadClient Client(FakeNomadApi nomad)
        => new(nomad.Address, null, NullLogger<NomadClient>.Instance);

    /// <summary>
    /// A stateful slice of the Nomad API for one job named "api": read, revert and stop the job,
    /// and read, write and delete its variable.
    /// </summary>
    private sealed class FakeNomadApi : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly object _gate = new();

        public bool JobExists { get; set; } = true;
        public long JobVersion { get; set; } = 1;

        /// <summary>Every Nomad Variable, by path.</summary>
        public Dictionary<string, Dictionary<string, string>> Vars { get; } = [];

        /// <summary>When each variable was last written; writes through the API count on from 1000.</summary>
        public Dictionary<string, long> ModifyIndex { get; } = [];
        private long _index = 1000;

        /// <summary>The job's own secrets variable.</summary>
        public Dictionary<string, string>? Variable
        {
            get => Vars.TryGetValue(JobVarPath, out var v) ? v : null;
            set
            {
                if (value is null)
                {
                    Vars.Remove(JobVarPath);
                }
                else
                {
                    Vars[JobVarPath] = value;
                }
            }
        }

        private const string JobVarPath = "nomad/jobs/api";

        public List<(string Method, string Path, string Body)> Requests { get; } = [];

        /// <summary>The job last registered with POST /v1/jobs (its JSON), which GET /v1/job/api returns.</summary>
        public string? SubmittedJob { get; set; }

        /// <summary>The spec of every version registered with POST /v1/jobs; a revert registers an old one again.</summary>
        public Dictionary<long, string> Specs { get; } = [];

        /// <summary>What GET /v1/job/api/deployments returns (a JSON array); null answers 404, like a job without deployments.</summary>
        public string? Deployments { get; set; }

        public FakeNomadApi()
        {
            var port = FreePort();
            Address = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Address { get; }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                var method = ctx.Request.HttpMethod;
                var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
                var prefix = ctx.Request.QueryString["prefix"];
                int status;
                string response;
                lock (_gate)
                {
                    Requests.Add((method, path, body));
                    (status, response) = Handle(method, path, body, prefix);
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                if (bytes.Length > 0) // an empty write ends the response twice, which garbles the next one
                {
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                }

                ctx.Response.Close();
            }
        }

        private (int, string) Handle(string method, string path, string body, string? prefix)
        {
            if (path == "/v1/vars" && method == "GET")
            {
                return (200, JsonSerializer.Serialize(
                    Vars.Keys.Where(k => prefix is null || k.StartsWith(prefix, StringComparison.Ordinal))
                        .Select(k => new { Path = k, ModifyIndex = ModifyIndex.GetValueOrDefault(k) })));
            }

            if (path.StartsWith("/v1/var/", StringComparison.Ordinal))
            {
                var varPath = path["/v1/var/".Length..];
                switch (method)
                {
                    case "GET":
                        return Vars.TryGetValue(varPath, out var items)
                            ? (200, JsonSerializer.Serialize(new { Path = varPath, Items = items }))
                            : (404, "variable not found");
                    case "PUT":
                        ModifyIndex[varPath] = ++_index;
                        Vars[varPath] = Prop(JsonDocument.Parse(body).RootElement, "Items").EnumerateObject()
                            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                        return (200, body);
                    case "DELETE":
                        Vars.Remove(varPath);
                        return (200, "");
                }
            }

            switch (method, path)
            {
                case ("GET", "/v1/job/api"):
                    if (!JobExists)
                    {
                        return (404, "job not found");
                    }

                    var job = SubmittedJob is null ? new System.Text.Json.Nodes.JsonObject { ["ID"] = "api" }
                        : System.Text.Json.Nodes.JsonNode.Parse(SubmittedJob)!.AsObject();
                    job["Version"] = JobVersion;
                    job["Status"] = "running";
                    job["Stop"] = false;
                    return (200, job.ToJsonString());
                case ("POST", "/v1/jobs"):
                    SubmittedJob = Prop(JsonDocument.Parse(body).RootElement, "Job").GetRawText();
                    JobVersion = JobExists ? JobVersion + 1 : 0;
                    JobExists = true;
                    Specs[JobVersion] = SubmittedJob;
                    return (200, "{\"EvalID\":\"e0\"}");
                case ("POST", "/v1/job/api/revert"):
                    var to = Prop(JsonDocument.Parse(body).RootElement, "JobVersion").GetInt64();
                    JobVersion++;
                    if (Specs.TryGetValue(to, out var spec))
                    {
                        SubmittedJob = Specs[JobVersion] = spec;
                    }

                    return (200, "{\"EvalID\":\"e1\"}");
                case ("POST", _) when path.StartsWith("/v1/deployment/", StringComparison.Ordinal):
                    return (200, "{}");
                case ("GET", "/v1/job/api/deployments") when Deployments is not null:
                    return (200, Deployments);
                case ("DELETE", "/v1/job/api"):
                    return (200, "{\"EvalID\":\"e2\"}");
                default:
                    return (404, "not found");
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Close();
        }

        private static int FreePort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
    }
}
