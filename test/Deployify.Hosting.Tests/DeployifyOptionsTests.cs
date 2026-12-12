using System;
using System.Collections.Generic;
using System.IO;
using Deployify.Core.Models;
using Deployify.Hosting;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Xunit;

namespace Deployify.Hosting.Tests;

public class DeployifyOptionsTests
{
    private static IConfiguration Section(Dictionary<string, string?> values)
        => new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Deployify");

    [Fact]
    public void Resolve_KeepsCodeSettings_WhenNothingIsConfigured()
    {
        var code = new DeployifyDeployOptions
        {
            Environment = "prod",
            Target = DeploymentTargetType.Helm,
            Publish = false,
            ImageTag = "1.2.3",
            HealthGate = false,
            AutoRollback = false,
            HealthTimeout = TimeSpan.FromMinutes(3),
            AutoApprove = true,
            AllowMutableTag = true,
            RequireDigest = true,
            RequireSignature = true
        };

        var resolved = DeployifyDeployStep.Resolve(code, Section([]));

        resolved.Environment.ShouldBe("prod");
        resolved.Target.ShouldBe(DeploymentTargetType.Helm);
        resolved.Publish.ShouldBeFalse();
        resolved.ImageTag.ShouldBe("1.2.3");
        resolved.HealthGate.ShouldBeFalse();
        resolved.AutoRollback.ShouldBeFalse();
        resolved.HealthTimeout.ShouldBe(TimeSpan.FromMinutes(3));
        resolved.AutoApprove.ShouldBeTrue();
        resolved.AllowMutableTag.ShouldBeTrue();
        resolved.RequireDigest.ShouldBeTrue();
        resolved.RequireSignature.ShouldBeTrue();
    }

    [Fact]
    public void Resolve_ConfigurationWinsOverCode()
    {
        var resolved = DeployifyDeployStep.Resolve(new DeployifyDeployOptions { Environment = "prod" }, Section(new()
        {
            ["Deployify:Environment"] = "staging",
            ["Deployify:Target"] = "kubernetes",
            ["Deployify:Publish"] = "false",
            ["Deployify:ImageTag"] = "abc123",
            ["Deployify:HealthTimeoutSeconds"] = "90",
            ["Deployify:AutoApprove"] = "TRUE",
            ["Deployify:AllowMutableTag"] = "true",
            ["Deployify:RequireDigest"] = "true",
            ["Deployify:RequireSignature"] = "true"
        }));

        resolved.Environment.ShouldBe("staging");
        resolved.Target.ShouldBe(DeploymentTargetType.Kubernetes);
        resolved.Publish.ShouldBeFalse();
        resolved.ImageTag.ShouldBe("abc123");
        resolved.HealthTimeout.ShouldBe(TimeSpan.FromSeconds(90));
        resolved.AutoApprove.ShouldBeTrue();
        resolved.AllowMutableTag.ShouldBeTrue();
        resolved.RequireDigest.ShouldBeTrue();
        resolved.RequireSignature.ShouldBeTrue();
    }

    [Fact]
    public void Resolve_LeavesMutableTagsAndDigestsToTheDefaults()
    {
        var resolved = DeployifyDeployStep.Resolve(new DeployifyDeployOptions(), Section([]));

        resolved.AllowMutableTag.ShouldBeFalse();
        resolved.RequireDigest.ShouldBeFalse();
        resolved.RequireSignature.ShouldBeFalse();
    }

    [Fact]
    public void Resolve_Prune_LeavesItToTheEnvironment_UnlessSet()
    {
        var unset = DeployifyDeployStep.Resolve(new DeployifyDeployOptions(), Section([]));
        unset.Prune.ShouldBeNull();
        unset.ForcePrune.ShouldBeFalse();

        DeployifyDeployStep.Resolve(new DeployifyDeployOptions { Prune = true, ForcePrune = true }, Section([]))
            .ShouldSatisfyAllConditions(o => o.Prune.ShouldBe(true), o => o.ForcePrune.ShouldBeTrue());

        var configured = DeployifyDeployStep.Resolve(new DeployifyDeployOptions { Prune = true }, Section(new()
        {
            ["Deployify:Prune"] = "false",
            ["Deployify:ForcePrune"] = "true"
        }));
        configured.Prune.ShouldBe(false);
        configured.ForcePrune.ShouldBeTrue();
    }

    [Theory]
    [InlineData("Deployify:AutoApprove", "yes", "true or false")]
    [InlineData("Deployify:Prune", "always", "true or false")]
    [InlineData("Deployify:RequireDigest", "on", "true or false")]
    [InlineData("Deployify:RequireSignature", "yes", "true or false")]
    [InlineData("Deployify:Target", "not a target!", "not a valid target ID")]
    [InlineData("Deployify:HealthTimeoutSeconds", "-5", "positive number")]
    public void Resolve_RejectsBadValues(string key, string value, string message)
    {
        var ex = Should.Throw<InvalidOperationException>(
            () => DeployifyDeployStep.Resolve(new DeployifyDeployOptions(), Section(new() { [key] = value })));
        ex.Message.ShouldContain(message);
    }

    [Fact]
    public void GetManifestPath_FollowsAspireOutputPathRules()
    {
        var appHost = Path.Combine(Path.GetTempPath(), "apphost");

        DeployifyDeployStep.GetManifestPath(null, appHost)
            .ShouldBe(Path.Combine(appHost, "aspire-output", "aspire-manifest.json"));
        DeployifyDeployStep.GetManifestPath("/out", appHost)
            .ShouldBe(Path.Combine("/out", "aspire-manifest.json"));
        DeployifyDeployStep.GetManifestPath("/out/custom.json", appHost)
            .ShouldBe("/out/custom.json");
    }
}
