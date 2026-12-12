using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

/// <summary>A request's image tag and rollout ID become CLI arguments: nothing that reads as an option gets through.</summary>
public sealed class RequestInputRulesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Actor s_jan = new("jan", ["developers"]);
    private readonly ControlPlaneFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Theory]
    [InlineData("v1.2.3")]
    [InlineData("3f9c2e1")]
    [InlineData("_build-42")]
    [InlineData("2026.12.12-rc.1")]
    public void Image_tags_follow_the_OCI_rules(string tag) => RequestInputRules.WhyNotImageTag(tag).ShouldBeNull();

    [Theory]
    [InlineData("--auto-approve")]
    [InlineData("-x")]
    [InlineData(".hidden")]
    [InlineData("v1 --prune")]
    [InlineData("v1;rm")]
    [InlineData("tag:latest")]
    public void Anything_else_is_not_an_image_tag(string tag) => RequestInputRules.WhyNotImageTag(tag).ShouldNotBeNull();

    [Fact]
    public void An_image_tag_has_at_most_128_characters()
    {
        RequestInputRules.WhyNotImageTag(new string('a', 128)).ShouldBeNull();
        RequestInputRules.WhyNotImageTag(new string('a', 129)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("20261204-101500-prod")]
    [InlineData("20261204-101500-eu.west-prod")]
    public void Rollout_ids_are_as_the_journal_writes_them(string id) => RequestInputRules.WhyNotRolloutId(id).ShouldBeNull();

    [Theory]
    [InlineData("--auto-approve")]
    [InlineData("latest")]
    [InlineData("20261204-101500-prod --prune")]
    [InlineData("20261204-101500-")]
    public void Anything_else_is_not_a_rollout_id(string id) => RequestInputRules.WhyNotRolloutId(id).ShouldNotBeNull();

    [Fact]
    public async Task A_request_with_an_option_for_a_tag_is_refused_before_the_CLI_runs()
    {
        var result = await _f.Requests.CreateAsync(s_jan,
            new RequestInput(RequestKind.Promote, "staging", "dev", "--auto-approve", null, null), "", Ct);

        result.Error!.ShouldContain("isn't an image tag");
        _f.Cli.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_request_with_an_option_for_a_rollout_is_refused_before_the_CLI_runs()
    {
        var result = await _f.Requests.CreateAsync(s_jan,
            new RequestInput(RequestKind.Rollback, "staging", null, null, "--require-signature", null), "", Ct);

        result.Error!.ShouldContain("isn't a rollout ID");
        _f.Cli.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void A_stored_request_that_was_changed_afterwards_still_cant_pass_an_option()
    {
        var request = new DeploymentRequest
        {
            Id = "20261204T170000Z-abcdef", Kind = RequestKind.Rollback, Environment = "prod",
            RequestedBy = "jan", RequestedAt = DateTimeOffset.UnixEpoch, RolloutId = "--prune"
        };

        Should.Throw<InvalidOperationException>(() => CliCommands.ForRun(request, new EnvironmentPolicy()))
            .Message.ShouldContain("isn't a rollout ID");
        Should.Throw<InvalidOperationException>(() => CliCommands.ForRun(
                request with { Kind = RequestKind.Promote, FromEnvironment = "staging", RolloutId = null, ImageTag = "-v" },
                new EnvironmentPolicy()))
            .Message.ShouldContain("isn't an image tag");
    }
}
