using System;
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
        Approvers = ["role:release-managers", "marie"]
    };

    private static Actor User(string name, params string[] roles) => new(name, roles);

    private static DeploymentRequest Request(string by = "jan", params Decision[] decisions) => new()
    {
        Id = "20261204T170000Z-abcdef",
        Kind = RequestKind.Promote,
        Environment = "prod",
        FromEnvironment = "staging",
        RequestedBy = by,
        RequestedAt = DateTimeOffset.UnixEpoch,
        RequiredApprovals = 2,
        Decisions = decisions
    };

    [Fact]
    public void Entries_match_user_names_and_roles_ignoring_case()
    {
        var marie = User("Marie", "Release-Managers");

        marie.Matches(["marie"]).ShouldBeTrue();
        marie.Matches(["role:release-managers"]).ShouldBeTrue();
        marie.Matches(["role:developers", "jan"]).ShouldBeFalse();
        marie.Matches(["release-managers"]).ShouldBeFalse(); // a role needs the role: prefix
    }

    [Fact]
    public void Without_deployers_everyone_may_request()
        => AccessPolicy.CanRequest(User("anyone"), new EnvironmentPolicy()).ShouldBeTrue();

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
        var request = Request(decisions: new Decision("marie", true, DateTimeOffset.UnixEpoch, null));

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
}
