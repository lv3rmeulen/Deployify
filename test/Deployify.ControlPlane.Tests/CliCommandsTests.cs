using System;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

public sealed class CliCommandsTests
{
    private static readonly Preview s_preview = new()
    {
        At = DateTimeOffset.UnixEpoch,
        Fingerprints = new System.Collections.Generic.Dictionary<string, string>
        {
            ["plan"] = Json.PlanFingerprint, ["promote"] = Json.PromoteFingerprint, ["rollback"] = Json.RollbackFingerprint
        }
    };

    private static DeploymentRequest Promote(string? tag = null) => new()
    {
        Id = "x", Kind = RequestKind.Promote, Environment = "prod", FromEnvironment = "staging", ImageTag = tag,
        RequestedBy = "jan", RequestedAt = DateTimeOffset.UnixEpoch, Preview = s_preview
    };

    [Fact]
    public void A_promote_records_the_digests_then_deploys_them_by_digest()
    {
        var commands = CliCommands.ForRun(Promote("5d07be1"), new EnvironmentPolicy());

        commands.Count.ShouldBe(2);
        commands[0].ShouldBe(["promote", "--from", "staging", "--to", "prod", "--image-tag", "5d07be1",
            "--expect-fingerprint", Json.PromoteFingerprint]);
        commands[1].ShouldBe(["apply", "--env", "prod", "--auto-approve", "--require-digest", "--expect-fingerprint", Json.PlanFingerprint]);
    }

    [Fact]
    public void RequireSignature_goes_to_promote_and_apply()
    {
        var commands = CliCommands.ForRun(Promote(), new EnvironmentPolicy { RequireSignature = true });

        commands[0].ShouldBe(["promote", "--from", "staging", "--to", "prod", "--require-signature",
            "--expect-fingerprint", Json.PromoteFingerprint]);
        commands[1].ShouldContain("--require-signature");
    }

    [Fact]
    public void A_rollback_undoes_the_named_rollout()
    {
        var request = Promote() with { Kind = RequestKind.Rollback, FromEnvironment = null, RolloutId = "20261204-101500-prod" };

        CliCommands.ForRun(request, new EnvironmentPolicy()).ShouldHaveSingleItem()
            .ShouldBe(["rollback", "--env", "prod", "--auto-approve", "--rollout", "20261204-101500-prod",
                "--expect-fingerprint", Json.RollbackFingerprint]);
    }

    [Fact]
    public void A_request_without_the_fingerprints_of_its_preview_cant_run()
    {
        Should.Throw<InvalidOperationException>(() => CliCommands.ForRun(Promote() with { Preview = null }, new EnvironmentPolicy()))
            .Message.ShouldContain("no valid fingerprint of its 'promote' preview");

        var tampered = s_preview with
        {
            Fingerprints = new System.Collections.Generic.Dictionary<string, string>
            {
                ["plan"] = "--auto-approve", ["promote"] = Json.PromoteFingerprint
            }
        };
        Should.Throw<InvalidOperationException>(() => CliCommands.ForRun(Promote() with { Preview = tampered }, new EnvironmentPolicy()))
            .Message.ShouldContain("'plan' preview");
    }

    [Fact]
    public void RequireSignature_goes_to_rollback_too()
    {
        var request = Promote() with { Kind = RequestKind.Rollback, FromEnvironment = null, RolloutId = "20261204-101500-prod" };

        CliCommands.ForRun(request, new EnvironmentPolicy { RequireSignature = true }).ShouldHaveSingleItem()
            .ShouldContain("--require-signature");
    }

    [Fact]
    public void Previews_change_nothing()
    {
        var promote = CliCommands.ForPreview(RequestKind.Promote, "prod", "staging", null, new EnvironmentPolicy());

        promote[0].ShouldBe(["promote", "--from", "staging", "--to", "prod", "--dry-run", "--output", "json"]);
        promote[1].ShouldBe(["plan", "--env", "prod", "--output", "json"]);
        CliCommands.ForPreview(RequestKind.Rollback, "prod", null, null, new EnvironmentPolicy()).ShouldHaveSingleItem()
            .ShouldBe(["rollback", "--env", "prod", "--dry-run", "--output", "json"]);
        CliCommands.ForPreview(RequestKind.Rollback, "prod", null, null, new EnvironmentPolicy { RequireSignature = true }, "20261204-101500-prod")
            .ShouldHaveSingleItem()
            .ShouldBe(["rollback", "--env", "prod", "--dry-run", "--output", "json", "--rollout", "20261204-101500-prod", "--require-signature"]);
    }

    [Fact]
    public void Reads_the_promote_preview()
    {
        var envelope = CliCommands.Envelope(Json.PromotePreview()).ShouldNotBeNull();

        CliCommands.PromoteTag(envelope).ShouldBe("5d07be1");
        var image = CliCommands.PromoteImages(envelope).ShouldHaveSingleItem();
        image.Service.ShouldBe("api");
        image.NeedsCopy.ShouldBeTrue();
        image.SignatureVerified.ShouldBe(true);
        image.Problem.ShouldBeNull();
        CliCommands.Messages(envelope, "promote").ShouldHaveSingleItem().ShouldBe(new PreviewMessage("warning", "worker has no health check", "promote"));
    }

    [Fact]
    public void A_failed_command_reports_its_error()
    {
        var envelope = CliCommands.Envelope(Json.PromotePreview(problem: "no digest recorded")).ShouldNotBeNull();

        CliCommands.Messages(envelope, "promote").ShouldContain(new PreviewMessage("error", "no digest recorded", "promote"));
        CliCommands.PromoteImages(envelope).ShouldHaveSingleItem().Problem.ShouldBe("no digest recorded");
    }

    [Fact]
    public void Reads_the_plan()
    {
        var plan = CliCommands.Plan(CliCommands.Envelope(Json.Plan)!).ShouldNotBeNull();

        plan.Update.ShouldBe(["api", "worker"]);
        plan.Delete.ShouldBe(["old"]);
        plan.Unknown.ShouldBe(["web"]);
        plan.Unchanged.ShouldBe(["redis"]);
        plan.DeletesOnApply.ShouldBeTrue();
        plan.Blocked.ShouldBeFalse();
    }

    [Fact]
    public void Reads_a_rollback_dry_run()
    {
        var rollback = CliCommands.Rollback(CliCommands.Envelope(Json.RollbackPreview(signaturesVerified: true))!).ShouldNotBeNull();

        rollback.RolloutId.ShouldBe("20261204-101500-prod");
        rollback.State.ShouldBe("succeeded");
        rollback.StartedAt.ShouldBe(new DateTimeOffset(2026, 12, 4, 10, 15, 0, TimeSpan.Zero));
        rollback.Services.ShouldBe([new PreviewRestore("api", "api-6d9f", false), new PreviewRestore("worker", null, true)]);
        rollback.SignaturesVerified.ShouldBe(true);
    }

    [Fact]
    public void Reads_drift_results_in_the_Core_spelling()
    {
        var reports = CliCommands.DriftReports(CliCommands.Envelope(Json.Drift)!, DateTimeOffset.UnixEpoch);

        reports.Count.ShouldBe(2);
        reports[0].Environment.ShouldBe("prod");
        reports[0].Status.ShouldBe("Drifted");
        reports[0].Entries.ShouldHaveSingleItem().ShouldBe(new State.DriftEntryView("worker", "Changed", "replicas", "1", "2"));
        reports[1].Status.ShouldBe("InSync");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Unhandled exception")]
    [InlineData("{\"no\": \"envelope\"}")]
    public void Output_that_isnt_an_envelope_is_ignored(string stdout)
        => CliCommands.Envelope(stdout).ShouldBeNull();
}
