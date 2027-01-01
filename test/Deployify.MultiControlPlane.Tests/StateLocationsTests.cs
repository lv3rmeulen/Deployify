using System.Collections.Generic;
using System.Linq;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.State;
using Deployify.Core.Models;
using Deployify.Core.State;
using Deployify.MultiControlPlane.Applications;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

public sealed class StateLocationsTests
{
    private static (string, string, IReadOnlyList<CatalogEnvironment>) App(string id, StateBackendConfig? state, params string[] environments)
        => (id, "/srv/" + id, [.. environments.Select((e, i) => new CatalogEnvironment(e, new EnvironmentConfig { State = state! }, EnvironmentPolicy.ViewOnly, i))]);

    private static StateBackendConfig S3(string bucket = "acme", string prefix = "deployify")
        => new() { Backend = StateBackendType.S3, S3 = new S3StateConfig { Bucket = bucket }, Prefix = prefix };

    private static StateBackendConfig Kubernetes(string context)
        => new() { Backend = StateBackendType.Kubernetes, Kubernetes = new KubernetesStateConfig { Context = context } };

    [Fact]
    public void The_default_prefix_in_one_bucket_is_a_conflict()
    {
        var conflict = StateLocations.FindConflicts([App("shop", S3(), "staging", "prod"), App("billing", S3(), "prod")]).ShouldHaveSingleItem();

        conflict.Involves("SHOP").ShouldBeTrue();
        conflict.Involves("billing").ShouldBeTrue();
        conflict.Involves("intranet").ShouldBeFalse();
        conflict.ToString().ShouldStartWith("shop (prod) and billing (prod) keep their state in the same place, s3://acme/deployify/prod.");
    }

    [Fact]
    public void Another_prefix_bucket_environment_or_cluster_is_not()
    {
        StateLocations.FindConflicts([App("shop", S3(prefix: "shop"), "prod"), App("billing", S3(prefix: "billing"), "prod")]).ShouldBeEmpty();
        StateLocations.FindConflicts([App("shop", S3("a"), "prod"), App("billing", S3("b"), "prod")]).ShouldBeEmpty();
        StateLocations.FindConflicts([App("shop", S3(), "prod"), App("billing", S3(), "live")]).ShouldBeEmpty();
        StateLocations.FindConflicts([App("shop", Kubernetes("eu"), "prod"), App("billing", Kubernetes("us"), "prod")]).ShouldBeEmpty();
    }

    [Fact]
    public void Local_state_is_told_apart_by_directory()
        => StateLocations.FindConflicts([App("shop", null, "prod"), App("billing", null, "prod")]).ShouldBeEmpty();

    [Fact]
    public void A_slash_around_the_prefix_makes_no_difference()
        => StateLocations.FindConflicts([App("shop", S3(prefix: "/x/"), "prod"), App("billing", S3(prefix: "x"), "prod")]).Count.ShouldBe(1);
}
