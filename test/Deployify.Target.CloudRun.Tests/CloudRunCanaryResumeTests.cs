using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>
/// A canary resumed by a process that didn't start it (the control plane, after a restart): the revision the
/// candidate shares the traffic with comes from the live split, so each step still moves the traffic.
/// </summary>
public sealed class CloudRunCanaryResumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeProcessRunner Live(params (string? Revision, bool Latest, int Percent, string? Tag)[] traffic)
        => new FakeProcessRunner().When(["services", "describe"], Fixtures.Ok(Fixtures.Service(6, 6, "api-4", "api-4", "True", traffic)));

    [Fact]
    public async Task TheFirstStep_SplitsBetweenTheServingRevisionAndTheCandidate()
    {
        var fake = Live(("api-3", false, 100, null), ("api-4", false, 0, "candidate"));

        var share = await Fixtures.Target(fake).ShiftTrafficAsync(Fixtures.Config(), "api", "6", 10, Ct);

        share.ShouldBe(10);
        fake.Single("update-traffic").Args.ShouldContain("api-3=90,api-4=10");
    }

    [Fact]
    public async Task ALaterStep_KeepsTheSameStableRevision()
    {
        var fake = Live(("api-3", false, 90, null), ("api-4", false, 10, "candidate"));

        var share = await Fixtures.Target(fake).ShiftTrafficAsync(Fixtures.Config(), "api", "6", 50, Ct);

        share.ShouldBe(50);
        fake.Single("update-traffic").Args.ShouldContain("api-3=50,api-4=50");
    }

    [Fact]
    public async Task ACandidateThatHasAllTheTraffic_NeedsNoChange()
    {
        var fake = Live(("api-4", false, 100, null));

        (await Fixtures.Target(fake).ShiftTrafficAsync(Fixtures.Config(), "api", "6", 100, Ct)).ShouldBe(100);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("update-traffic"));
    }

    [Fact]
    public async Task AnUnclearSplit_FailsTheStep_InsteadOfReportingItDone()
    {
        var fake = Live(("api-2", false, 50, null), ("api-3", false, 50, null), ("api-4", false, 0, "candidate"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Fixtures.Target(fake).ShiftTrafficAsync(Fixtures.Config(), "api", "6", 10, Ct));

        ex.Message.ShouldContain("Can't tell which revision");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("update-traffic"));
    }

    [Fact]
    public async Task Observing_JudgesTheCandidateRevision()
    {
        var fake = Live(("api-3", false, 90, null), ("api-4", false, 10, "candidate"))
            .When(["revisions", "describe"], Fixtures.Ok(Fixtures.Revision("api-4", "True")));

        var health = await Fixtures.Target(fake).ObserveCandidateAsync(Fixtures.Config(), "api", "6", Ct);

        health.State.ShouldBe(Core.Interfaces.HealthState.Healthy);
        fake.Single("revisions", "describe").Args.ShouldContain("api-4");
    }
}
