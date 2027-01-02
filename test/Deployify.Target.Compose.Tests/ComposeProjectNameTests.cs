using System;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>Compose refuses other project names; Deployify says so before it runs Compose (#18).</summary>
public sealed class ComposeProjectNameTests
{
    [Theory]
    [InlineData("shop", true)]
    [InlineData("shop-prod_2", true)]
    [InlineData("0shop", true)]
    [InlineData("Staging", false)]
    [InlineData("eu.prod", false)]
    [InlineData("-shop", false)]
    [InlineData("", false)]
    public void IsValid_FollowsComposesRule(string name, bool valid) => ComposeProjectName.IsValid(name).ShouldBe(valid);

    [Theory]
    [InlineData("Staging", "staging")]
    [InlineData("eu.prod", "eu-prod")]
    [InlineData("My App", "my-app")]
    [InlineData("__x", "x")]
    [InlineData("...", "deployify")]
    public void Normalize_GivesAValidName(string name, string normalized)
    {
        ComposeProjectName.Normalize(name).ShouldBe(normalized);
        ComposeProjectName.IsValid(normalized).ShouldBeTrue();
    }

    [Fact]
    public async Task Plan_WithAnInvalidName_StopsBeforeRunningCompose()
    {
        var fake = new FakeProcessRunner();
        var target = new ComposeDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };
        var config = Fixtures.ComposeConfig();
        config.TargetConfig["compose"] = JsonSerializer.SerializeToElement(new { projectName = "Staging" });
        using var dir = new TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => target.PlanAsync(Fixtures.SingleService("api"), config, dir.Path, TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("'Staging' isn't a name Docker Compose accepts");
        ex.Message.ShouldContain("'staging'");
        fake.Calls.ShouldBeEmpty();
    }
}
