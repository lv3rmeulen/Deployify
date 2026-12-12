using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Rollouts;

public sealed class RollbackImagesTests
{
    private static readonly DateTimeOffset s_start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private int _minutes;

    private static string Digest(char c) => "sha256:" + new string(c, 64);

    /// <summary>A record one minute after the previous one, so the list reads oldest first like the history does.</summary>
    private ReleaseRecord Record(ReleaseKind kind, ReleaseOutcome outcome = ReleaseOutcome.Succeeded, string? rollout = null,
        char? digest = null, string tag = "v1", params string[] services) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..12],
        Kind = kind,
        Outcome = outcome,
        Environment = "prod",
        At = s_start.AddMinutes(++_minutes),
        RolloutId = rollout,
        Images = digest is null && services.Length == 0
            ? []
            : [.. (services.Length == 0 ? ["api", "web"] : services)
                .Select(s => new ReleaseImage(s, $"ghcr.io/acme/{s}", tag, digest is { } d ? Digest(d) : null))]
    };

    private static IReadOnlyList<ReleaseRecord> NewestFirst(params ReleaseRecord[] oldestFirst) => [.. oldestFirst.Reverse()];

    [Fact]
    public void A_rollback_restores_the_images_of_the_deploy_before_the_rollout()
    {
        var history = NewestFirst(
            Record(ReleaseKind.Deploy, digest: 'a', tag: "v1"),
            Record(ReleaseKind.Publish, digest: 'b', tag: "v2"),
            Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b', tag: "v2"));

        var result = RollbackImages.Find(history, "r2", ["api", "web"]);

        result.Problem.ShouldBeNull();
        result.Images.Select(i => (i.Service, i.Digest)).ShouldBe([("api", Digest('a')), ("web", Digest('a'))]);
    }

    [Fact]
    public void Services_that_are_no_built_images_are_left_out()
    {
        var history = NewestFirst(
            Record(ReleaseKind.Deploy, digest: 'a', services: ["api"]),
            Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b', services: ["api"]));

        RollbackImages.Find(history, "r2", ["api", "redis"]).Images.ShouldHaveSingleItem().Service.ShouldBe("api");
        RollbackImages.Find(history, "r2", ["redis"]).ShouldBe(new RollbackImages.Result([], null));
    }

    [Fact]
    public void A_deploy_that_was_rolled_back_changed_nothing()
    {
        var history = NewestFirst(
            Record(ReleaseKind.Deploy, digest: 'a'),
            Record(ReleaseKind.Deploy, ReleaseOutcome.RolledBack, rollout: "r2", digest: 'x'),
            Record(ReleaseKind.Deploy, rollout: "r3", digest: 'c'));

        RollbackImages.Find(history, "r3", ["api"]).Images.ShouldHaveSingleItem().Digest.ShouldBe(Digest('a'));
    }

    [Fact]
    public void After_a_rollback_what_runs_is_what_ran_before_the_rollout_it_undid()
    {
        var history = NewestFirst(
            Record(ReleaseKind.Deploy, digest: 'a'),
            Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b'),
            Record(ReleaseKind.Rollback, rollout: "r2"),
            Record(ReleaseKind.Deploy, rollout: "r4", digest: 'd'));

        RollbackImages.Find(history, "r4", ["web"]).Images.ShouldHaveSingleItem().Digest.ShouldBe(Digest('a'));
    }

    [Fact]
    public void Unknown_images_block_the_check()
    {
        RollbackImages.Find([], "r1", ["api"]).Problem!.ShouldContain("no release history");

        RollbackImages.Find(NewestFirst(Record(ReleaseKind.Deploy, digest: 'a')), "r9", ["api"])
            .Problem!.ShouldContain("no longer has the deploy of rollout r9");

        RollbackImages.Find(NewestFirst(Record(ReleaseKind.Deploy, rollout: "r1", digest: 'a')), "r1", ["api"])
            .Problem!.ShouldContain("no earlier deploy");

        RollbackImages.Find(NewestFirst(
                Record(ReleaseKind.Deploy, digest: 'a'),
                Record(ReleaseKind.Deploy, ReleaseOutcome.Failed, digest: 'x'),
                Record(ReleaseKind.Deploy, rollout: "r3", digest: 'c')), "r3", ["api"])
            .Problem!.ShouldContain("failed partway");

        RollbackImages.Find(NewestFirst(
                Record(ReleaseKind.Deploy, digest: 'a'),
                Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b'),
                Record(ReleaseKind.Rollback, ReleaseOutcome.Failed, rollout: "r2"),
                Record(ReleaseKind.Deploy, rollout: "r4", digest: 'd')), "r4", ["api"])
            .Problem!.ShouldContain("didn't complete");
    }

    [Fact]
    public void An_image_without_a_digest_cant_be_verified()
        => RollbackImages.Find(NewestFirst(
                Record(ReleaseKind.Deploy, services: ["api"]),
                Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b', services: ["api"])), "r2", ["api"])
            .Problem!.ShouldContain("isn't pinned by digest");

    [Fact]
    public void A_service_that_wasnt_built_before_the_rollout_is_unknown()
        => RollbackImages.Find(NewestFirst(
                Record(ReleaseKind.Deploy, digest: 'a', services: ["api"]),
                Record(ReleaseKind.Deploy, rollout: "r2", digest: 'b', services: ["api", "worker"])), "r2", ["worker"])
            .Problem!.ShouldContain("has no image for worker");
}
