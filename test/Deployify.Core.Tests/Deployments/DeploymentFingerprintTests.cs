using System;
using Deployify.Core.Deployments;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Deployments;

public sealed class DeploymentFingerprintTests
{
    private static AspireManifest Manifest(string image = "docker.io/library/redis:7.4") => new()
    {
        Resources =
        {
            ["api"] = new AspireResource { Type = "project.v0", Path = "../Api/Api.csproj" },
            ["cache"] = new AspireResource { Type = "container.v0", Image = image }
        }
    };

    private static EnvironmentConfig Config(string tag = "v1") => new() { ImageTag = tag, OutputPath = "deployify-output" };

    private static string Apply(AspireManifest? manifest = null, EnvironmentConfig? config = null, string version = "1.4.0",
        string? pluginLock = null)
        => DeploymentFingerprint.ForApply(manifest ?? Manifest(), config ?? Config(), version, pluginLock);

    [Fact]
    public void Apply_is_the_same_for_the_same_inputs_and_shaped_like_a_fingerprint()
    {
        Apply().ShouldBe(Apply());
        DeploymentFingerprint.IsFingerprint(Apply()).ShouldBeTrue();
    }

    [Fact]
    public void Apply_leaves_out_the_digests_promote_records()
    {
        var config = Config();
        var before = Apply(config: config);

        config.PublishedImages.Record("reg.example.com/api", "v1", "sha256:" + new string('a', 64), DateTimeOffset.UnixEpoch);

        Apply(config: config).ShouldBe(before);
    }

    [Fact]
    public void Apply_changes_with_anything_else_that_changes_what_is_deployed()
    {
        var before = Apply();

        Apply(manifest: Manifest("docker.io/library/redis:8.0")).ShouldNotBe(before);
        Apply(config: Config("v2")).ShouldNotBe(before);
        Apply(version: "1.5.0").ShouldNotBe(before);
        Apply(pluginLock: "{ }").ShouldNotBe(before);
        Apply(pluginLock: "{\r\n}").ShouldBe(Apply(pluginLock: "{\n}"));
    }

    [Fact]
    public void Promote_depends_on_the_images_not_their_order()
    {
        var api = new DeploymentFingerprint.PromotedImage("api", "staging/api", "v1", "prod/api", "v1", "sha256:" + new string('a', 64));
        var web = new DeploymentFingerprint.PromotedImage("web", "staging/web", "v1", "prod/web", "v1", "sha256:" + new string('b', 64));

        DeploymentFingerprint.ForPromote([api, web]).ShouldBe(DeploymentFingerprint.ForPromote([web, api]));
        DeploymentFingerprint.ForPromote([api, web with { Digest = "sha256:" + new string('c', 64) }])
            .ShouldNotBe(DeploymentFingerprint.ForPromote([api, web]));
    }

    [Fact]
    public void Rollback_changes_when_a_newer_rollout_appears()
    {
        (string, string?)[] restores = [("api", "api-6d9f"), ("worker", null)];
        var before = DeploymentFingerprint.ForRollback("20261204-101500-prod", restores, []);

        DeploymentFingerprint.ForRollback("20261204-101500-prod", [.. restores], []).ShouldBe(before);
        DeploymentFingerprint.ForRollback("20261204-101500-prod", restores, ["20261205-090000-prod"]).ShouldNotBe(before);
        DeploymentFingerprint.ForRollback("20261204-101500-prod", [("api", "api-6d9e"), ("worker", null)], []).ShouldNotBe(before);
    }

    [Fact]
    public void A_mismatch_says_what_changed()
    {
        DeploymentFingerprint.Mismatch(Apply(), Apply(), "What apply would deploy").ShouldBeNull();
        DeploymentFingerprint.Mismatch(new string('0', 64), Apply(), "What apply would deploy")!
            .ShouldStartWith("What apply would deploy changed since it was previewed");
    }
}
