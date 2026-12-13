using System;
using System.Linq;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

public sealed class AccessPolicyTests
{
    private static readonly EnvironmentPolicy s_prod = new()
    {
        RequiredApprovals = 2,
        Deployers = ["role:developers"],
        Approvers = ["role:release-managers", "user:marie"]
    };

    private static Actor User(string name, params string[] roles) => new(name, roles);

    private static DeploymentRequest Request(string by = "jan", params Decision[] decisions) => new()
    {
        Id = "20261204T170000Z-abcdef",
        Kind = RequestKind.Promote,
        Environment = "prod",
        FromEnvironment = "staging",
        RequestedBy = by,
        RequestedById = by,
        RequestedAt = DateTimeOffset.UnixEpoch,
        RequiredApprovals = 2,
        Decisions = decisions
    };

    [Fact]
    public void Entries_match_user_ids_exactly_and_roles_ignoring_case()
    {
        var marie = new Actor("Marie Peeters", ["Release-Managers"]) { Id = "0f3c-marie" };

        marie.Matches(["user:0f3c-marie"]).ShouldBeTrue();
        marie.Matches(["role:release-managers"]).ShouldBeTrue();
        marie.Matches(["user:0F3C-MARIE"]).ShouldBeFalse(); // IDs are compared exactly
        marie.Matches(["role:developers", "user:jan"]).ShouldBeFalse();
        marie.Matches(["release-managers"]).ShouldBeFalse(); // a role needs the role: prefix
    }

    [Fact]
    public void A_user_name_names_nobody_whatever_the_user_calls_themselves()
    {
        var impostor = new Actor("marie", []) { Id = "someone-else" };

        impostor.Matches(["marie", "Marie Peeters", "user:marie"]).ShouldBeFalse();
        AccessPolicy.WhyNotDecide(impostor, Request(), s_prod)!.ShouldContain("not an approver");
    }

    [Fact]
    public void Without_deployers_only_approvers_may_request()
    {
        var policy = new EnvironmentPolicy { Approvers = ["role:release-managers"] };

        AccessPolicy.CanRequest(User("anyone"), policy).ShouldBeFalse();
        AccessPolicy.CanRequest(User("lies", "release-managers"), policy).ShouldBeTrue();
    }

    [Fact]
    public void A_star_lets_every_signed_in_user_request()
        => AccessPolicy.CanRequest(User("anyone"), new EnvironmentPolicy { Deployers = ["*"] }).ShouldBeTrue();

    [Fact]
    public void An_environment_without_rules_is_view_only()
    {
        var anyone = new Actor("x", ["release-managers"]);

        AccessPolicy.CanRequest(anyone, EnvironmentPolicy.ViewOnly).ShouldBeFalse();
        AccessPolicy.CanReleaseLock(anyone, EnvironmentPolicy.ViewOnly).ShouldBeFalse();
        new ControlPlaneOptions().Policy("prod").IsViewOnly.ShouldBeTrue();
    }

    [Fact]
    public void A_request_needs_an_approval_unless_told_otherwise()
        => new EnvironmentPolicy().RequiredApprovals.ShouldBe(1);

    [Fact]
    public void A_request_without_a_recorded_requester_cant_be_approved()
        => AccessPolicy.WhyNotDecide(User("marie"), Request() with { RequestedById = null }, s_prod)!
            .ShouldContain("doesn't record who made it");

    [Fact]
    public void With_deployers_only_they_and_approvers_may_request()
    {
        AccessPolicy.CanRequest(User("jan", "developers"), s_prod).ShouldBeTrue();
        AccessPolicy.CanRequest(User("marie"), s_prod).ShouldBeTrue();
        AccessPolicy.CanRequest(User("guest"), s_prod).ShouldBeFalse();
    }

    [Fact]
    public void An_approver_may_decide_on_someone_elses_request()
        => AccessPolicy.WhyNotDecide(User("marie"), Request(), s_prod).ShouldBeNull();

    [Fact]
    public void Nobody_approves_their_own_request()
        => AccessPolicy.WhyNotDecide(User("marie"), Request(by: "marie"), s_prod).ShouldBe("You can't approve your own request.");

    [Fact]
    public void Non_approvers_may_not_decide()
        => AccessPolicy.WhyNotDecide(User("jan", "developers"), Request(by: "piet"), s_prod)!.ShouldContain("not an approver");

    [Fact]
    public void An_approver_decides_once()
    {
        var request = Request(decisions: new Decision("marie", true, DateTimeOffset.UnixEpoch, null) { ById = "marie" });

        AccessPolicy.WhyNotDecide(User("marie"), request, s_prod).ShouldBe("You have already decided on this request.");
        AccessPolicy.WhyNotDecide(User("lies", "release-managers"), request, s_prod).ShouldBeNull();
    }

    [Fact]
    public void Without_approvers_nobody_can_decide()
        => AccessPolicy.WhyNotDecide(User("marie"), Request(), new EnvironmentPolicy { RequiredApprovals = 1 })!
            .ShouldContain("No approvers are configured");

    [Fact]
    public void Only_pending_requests_are_decided_on()
        => AccessPolicy.WhyNotDecide(User("marie"), Request() with { Status = RequestStatus.Running }, s_prod)
            .ShouldBe("The request is no longer waiting for approval.");

    [Fact]
    public void A_request_is_approved_once_it_has_enough_approvals()
    {
        var one = new Decision("marie", true, DateTimeOffset.UnixEpoch, null);
        var two = new Decision("lies", true, DateTimeOffset.UnixEpoch, null);
        var no = new Decision("piet", false, DateTimeOffset.UnixEpoch, null);

        AccessPolicy.IsApproved(Request(decisions: one)).ShouldBeFalse();
        AccessPolicy.IsApproved(Request(decisions: [one, no])).ShouldBeFalse();
        AccessPolicy.IsApproved(Request(decisions: [one, two])).ShouldBeTrue();
        AccessPolicy.IsApproved(Request() with { RequiredApprovals = 0 }).ShouldBeTrue();
    }

    [Fact]
    public void The_requester_or_an_approver_may_cancel_before_it_starts()
    {
        AccessPolicy.CanCancel(User("jan"), Request(by: "jan"), s_prod).ShouldBeTrue();
        AccessPolicy.CanCancel(User("marie"), Request(by: "jan"), s_prod).ShouldBeTrue();
        AccessPolicy.CanCancel(User("piet"), Request(by: "jan"), s_prod).ShouldBeFalse();
        AccessPolicy.CanCancel(User("jan"), Request(by: "jan") with { Status = RequestStatus.Running }, s_prod).ShouldBeFalse();
    }

    [Fact]
    public void Only_approvers_release_locks()
    {
        AccessPolicy.CanReleaseLock(User("lies", "release-managers"), s_prod).ShouldBeTrue();
        AccessPolicy.CanReleaseLock(User("jan", "developers"), s_prod).ShouldBeFalse();
    }

    [Fact]
    public void Startup_refuses_rules_that_name_users_by_name_or_can_never_run()
    {
        var options = new ControlPlaneOptions
        {
            Environments =
            {
                ["prod"] = new EnvironmentPolicy { Approvers = ["marie", "*"], Deployers = ["role:"] },
                ["qa"] = new EnvironmentPolicy { RequiredApprovals = 2 },
                ["dev"] = new EnvironmentPolicy { RequiredApprovals = 0, Deployers = ["*"] }
            }
        };

        var problems = options.Validate().ToList();

        problems.ShouldContain(p => p.Contains("prod:Approvers: 'marie' must be user:<id>"));
        problems.ShouldContain(p => p.Contains("prod:Approvers: '*' isn't allowed"));
        problems.ShouldContain(p => p.Contains("prod:Deployers: 'role:' must be"));
        problems.ShouldContain(p => p.Contains("qa needs 2 approval(s) but lists no Approvers"));
        problems.ShouldNotContain(p => p.Contains("dev"));
    }

    [Fact]
    public void Startup_refuses_viewers_named_by_name()
    {
        var options = new ControlPlaneOptions { Viewers = ["marie", "role:support", "*"] };

        var problems = options.Validate().ToList();

        problems.ShouldHaveSingleItem().ShouldContain("ControlPlane:Viewers: 'marie' must be user:<id>");
    }

    [Fact]
    public void Without_viewers_everyone_signed_in_may_view()
        => AccessPolicy.CanView(User("anyone"), new ControlPlaneOptions()).ShouldBeTrue();

    [Fact]
    public void With_viewers_only_they_and_the_deployers_and_approvers_may_view()
    {
        var options = new ControlPlaneOptions
        {
            Viewers = ["role:support", "user:auditor"],
            Environments = { ["prod"] = s_prod }
        };

        AccessPolicy.CanView(User("anyone"), options).ShouldBeFalse();
        AccessPolicy.CanView(User("ann", "Support"), options).ShouldBeTrue();
        AccessPolicy.CanView(User("auditor"), options).ShouldBeTrue();
        AccessPolicy.CanView(User("jan", "developers"), options).ShouldBeTrue(); // a deployer of prod
        AccessPolicy.CanView(User("marie"), options).ShouldBeTrue();             // an approver of prod
    }

    [Fact]
    public void A_star_among_the_deployers_lets_everyone_view()
    {
        var options = new ControlPlaneOptions
        {
            Viewers = ["role:support"],
            Environments = { ["dev"] = new EnvironmentPolicy { RequiredApprovals = 0, Deployers = ["*"] } }
        };

        AccessPolicy.CanView(User("anyone"), options).ShouldBeTrue();
    }
}
