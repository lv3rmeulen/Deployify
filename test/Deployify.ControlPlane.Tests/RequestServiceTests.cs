using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

/// <summary>Making, deciding on and running requests, with a fake CLI and real (local) state.</summary>
public sealed class RequestServiceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Actor s_jan = new("jan", ["developers"]);
    private static readonly Actor s_marie = new("marie", []);
    private static readonly Actor s_lies = new("lies", ["release-managers"]);

    private readonly ControlPlaneFixture _f = new();

    public RequestServiceTests()
    {
        _f.Cli.When("promote", new CliResult(0, Json.PromotePreview(), ""), dryRun: true)
            .When("plan", new CliResult(0, Json.Plan, ""))
            .When("rollback", new CliResult(0, Json.RollbackPreview(), ""), dryRun: true)
            .When("promote", new CliResult(0, "Recorded 1 digest for prod.\n", ""))
            .When("apply", new CliResult(0, "Deploying api…\nDone.\n", ""))
            .When("rollback", new CliResult(0, "Rolled back.\n", ""));
    }

    public void Dispose() => _f.Dispose();

    private static RequestInput PromoteToProd(string? note = "checkout v2") => new(RequestKind.Promote, "prod", null, null, null, note);

    private async Task<DeploymentRequest> WaitUntilFinishedAsync(DeploymentRequest request)
    {
        for (var i = 0; i < 200; i++)
        {
            var current = _f.Requests.Get(request.Environment, request.Id)!;
            if (current.Status is RequestStatus.Succeeded or RequestStatus.Failed)
            {
                return current;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException("The run didn't finish.");
    }

    [Fact]
    public async Task A_promote_to_prod_waits_for_an_approver_with_its_preview()
    {
        var result = await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "https://ignored.test/", Ct);

        result.Error.ShouldBeNull();
        var request = result.Request.ShouldNotBeNull();
        request.Status.ShouldBe(RequestStatus.Pending);
        request.FromEnvironment.ShouldBe("staging"); // from ControlPlane:Environments:prod:PromoteFrom
        request.ImageTag.ShouldBe("5d07be1");        // what the preview would promote
        request.RequiredApprovals.ShouldBe(1);
        request.Url.ShouldBe($"https://deploy.acme.test/requests/prod/{request.Id}");
        request.Preview!.Images.ShouldHaveSingleItem().Service.ShouldBe("api");
        request.Preview.Plan!.Update.ShouldBe(["api", "worker"]);
        _f.Cli.RunCommands.ShouldBeEmpty(); // only the --output json previews ran

        // Stored in prod's own state, where a restarted control plane finds it.
        await using var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod"));
        (await RequestStore.ReadAsync(state, request.Id, Ct)).ShouldNotBeNull().Status.ShouldBe(RequestStatus.Pending);
    }

    [Fact]
    public async Task Approval_runs_promote_then_apply_as_the_requester_with_a_link_back()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct)).Request!;

        (await _f.Requests.DecideAsync(s_jan, "prod", request.Id, true, null, Ct)).Error.ShouldBe("You are not an approver of prod.");
        var approved = await _f.Requests.DecideAsync(s_lies, "prod", request.Id, true, "ship it", Ct);
        approved.Error.ShouldBeNull();

        var done = await WaitUntilFinishedAsync(request);
        done.Status.ShouldBe(RequestStatus.Succeeded);
        done.Decisions.ShouldHaveSingleItem().ShouldBe(new Decision("lies", true, _f.Time.Now, "ship it") { ById = "lies" });
        done.Steps.Select(s => s.ExitCode).ShouldBe([0, 0]);
        done.Log.Select(l => l.Text).ShouldContain("Done.");

        var runs = _f.Cli.Calls.Where(c => !c.Args.Contains("--output")).ToList();
        runs.Select(c => c.Args[0]).ShouldBe(["promote", "apply"]);
        runs[0].Args.ShouldContain("--require-signature"); // prod requires signatures
        runs[1].Environment!["DEPLOYIFY_ACTOR"].ShouldBe("jan");
        runs[1].Environment!["DEPLOYIFY_RUN_URL"].ShouldBe(done.Url!);
    }

    [Fact]
    public async Task A_run_stops_at_the_first_failing_command()
    {
        _f.Cli.When("promote", new CliResult(1, "", "copy failed"));
        var request = (await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct)).Request!;

        await _f.Requests.DecideAsync(s_marie, "prod", request.Id, true, null, Ct);
        var done = await WaitUntilFinishedAsync(request);

        done.Status.ShouldBe(RequestStatus.Failed);
        done.Error!.ShouldContain("exit code 1");
        _f.Cli.RunCommands.Select(a => a[0]).ShouldBe(["promote"]);
    }

    [Fact]
    public async Task A_rejection_ends_the_request_without_running_anything()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct)).Request!;

        var rejected = await _f.Requests.DecideAsync(s_marie, "prod", request.Id, false, "not on a Friday", Ct);

        rejected.Request!.Status.ShouldBe(RequestStatus.Rejected);
        (await _f.Requests.DecideAsync(s_lies, "prod", request.Id, true, null, Ct)).Error
            .ShouldBe("The request is no longer waiting for approval.");
        _f.Cli.RunCommands.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_environment_without_approvals_runs_right_away()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "staging", null, null, null, null), "https://cp.test/", Ct)).Request!;

        request.Status.ShouldBe(RequestStatus.Queued);
        request.FromEnvironment.ShouldBe("dev");
        (await WaitUntilFinishedAsync(request)).Status.ShouldBe(RequestStatus.Succeeded);
        _f.Cli.RunCommands.Select(a => a[0]).ShouldBe(["promote", "apply"]);
    }

    [Fact]
    public async Task A_preview_that_finds_a_problem_stores_nothing()
    {
        _f.Cli.When("promote", new CliResult(1, Json.PromotePreview(problem: "api has no digest recorded in staging"), ""), dryRun: true);

        var result = await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct);

        result.Request.ShouldBeNull();
        result.Error!.ShouldContain("api has no digest recorded in staging");
        _f.Requests.List().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rollback_names_the_rollout_it_undoes()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Rollback, "staging", null, null, null, null), "", Ct)).Request!;

        request.RolloutId.ShouldBe("20261204-101500-prod");
        await WaitUntilFinishedAsync(request);
        _f.Cli.RunCommands.ShouldHaveSingleItem().ShouldBe(["rollback", "--env", "staging", "--auto-approve", "--rollout", "20261204-101500-prod",
            "--expect-fingerprint", Json.RollbackFingerprint]);
    }

    [Fact]
    public async Task A_run_is_held_to_the_fingerprints_its_preview_reported()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "staging", "dev", null, null, null), "", Ct)).Request!;

        request.Preview!.Fingerprints.ShouldBe(new System.Collections.Generic.Dictionary<string, string>
        {
            ["promote"] = Json.PromoteFingerprint, ["plan"] = Json.PlanFingerprint
        });
        await WaitUntilFinishedAsync(request);
        _f.Cli.RunCommands[0][0].ShouldBe("promote");
        _f.Cli.RunCommands[0].TakeLast(2).ShouldBe(["--expect-fingerprint", Json.PromoteFingerprint]);
        _f.Cli.RunCommands[1][0].ShouldBe("apply");
        _f.Cli.RunCommands[1].TakeLast(2).ShouldBe(["--expect-fingerprint", Json.PlanFingerprint]);
    }

    [Fact]
    public async Task A_preview_without_fingerprints_is_refused()
    {
        _f.Cli.When("plan", new CliResult(0, Json.Plan.Replace($"\"fingerprint\": \"{Json.PlanFingerprint}\"", "\"jobs\": []"), ""));

        var result = await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "staging", "dev", null, null, null), "", Ct);

        result.Error!.ShouldContain("deployify plan reported no fingerprint");
    }

    [Fact]
    public async Task A_rollback_is_previewed_with_a_dry_run_that_names_what_it_restores()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Rollback, "staging", null, null, null, null), "", Ct)).Request!;

        _f.Cli.Calls.ShouldContain(c => c.Args.SequenceEqual(new[] { "rollback", "--env", "staging", "--dry-run", "--output", "json" }));
        request.Preview!.Restores.Select(r => r.Service).ShouldBe(["api", "worker"]);
        request.Preview.Restores[1].Removes.ShouldBeTrue();
    }

    [Fact]
    public async Task A_rollback_that_would_bring_back_unsigned_images_is_refused_before_approval()
    {
        const string why = "--require-signature is set, but 1 of 2 image(s) have no signature prod trusts";
        _f.Cli.When("rollback", new CliResult(1, Json.RollbackPreview(signaturesVerified: false, error: why), ""), dryRun: true);

        var result = await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Rollback, "prod", null, null, null, null), "", Ct);

        result.Error!.ShouldContain("no signature prod trusts");
        _f.Cli.Calls.ShouldContain(c => c.Args[0] == "rollback" && c.Args.Contains("--require-signature"));
        _f.Requests.OpenSummaries().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rollback_with_nothing_left_to_undo_is_refused()
    {
        _f.Cli.When("rollback", new CliResult(0, Json.RollbackPreview(nothingLeft: true), ""), dryRun: true);

        (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Rollback, "staging", null, null, null, null), "", Ct))
            .Error!.ShouldContain("nothing left to roll back");
    }

    [Fact]
    public async Task Requests_need_a_known_source_other_than_the_target()
    {
        (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "prod", "prod", null, null, null), "", Ct)).Error
            .ShouldBe("An environment can't be promoted to itself.");
        (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "prod", "qa", null, null, null), "", Ct)).Error
            .ShouldBe("There is no environment 'qa' to promote from.");
        (await _f.Requests.CreateAsync(s_jan, new RequestInput(RequestKind.Promote, "base", "dev", null, null, null), "", Ct)).Error
            .ShouldBe("There is no environment 'base' in deployify-state.json."); // abstract
    }

    [Fact]
    public async Task The_requester_can_cancel_a_pending_request()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct)).Request!;

        (await _f.Requests.CancelAsync(new Actor("piet", []), "prod", request.Id, Ct)).Error.ShouldNotBeNull();
        var cancelled = await _f.Requests.CancelAsync(s_jan, "prod", request.Id, Ct);

        cancelled.Request!.Status.ShouldBe(RequestStatus.Cancelled);
        _f.Requests.OpenSummaries().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_run_cut_off_by_a_restart_is_marked_failed_not_run_again()
    {
        var request = (await _f.Requests.CreateAsync(s_jan, PromoteToProd(), "", Ct)).Request!;
        await using (var state = _f.Catalog.Open(await _f.EnvironmentAsync("prod")))
        {
            await RequestStore.UpdateAsync(state, request.Id, r => r with { Status = RequestStatus.Running }, Ct);
        }

        var restarted = new RequestService(_f.Catalog, _f.Cli, _f.Notifier, _f.Refresher,
            Microsoft.Extensions.Options.Options.Create(_f.Options), _f.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RequestService>.Instance);
        await restarted.StartAsync(Ct);

        var loaded = restarted.Get("prod", request.Id).ShouldNotBeNull();
        loaded.Status.ShouldBe(RequestStatus.Failed);
        loaded.Error!.ShouldContain("restarted");
        _f.Cli.RunCommands.ShouldBeEmpty();
    }
}
