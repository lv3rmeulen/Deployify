using Shouldly;
using Xunit;

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>Each environment gets an app of its own, however long its name is.</summary>
public sealed class DoAppNameTests
{
    private static DoTargetConfig For(string environment, string? appName = null) => new() { DeployifyEnvironment = environment, AppName = appName };

    [Theory]
    [InlineData("prod", "deployify-prod")]
    [InlineData("PR_42", "deployify-pr-42")]
    public void TheDefault_FollowsTheEnvironment(string environment, string expected)
    {
        var cfg = For(environment);

        cfg.EffectiveAppName.ShouldBe(expected);
        cfg.FormerAppName.ShouldBeNull();
    }

    [Fact]
    public void LongEnvironmentNames_DontShareAnApp()
    {
        var page = For("preview-feature-login-page");
        var form = For("preview-feature-login-form");

        page.EffectiveAppName.ShouldNotBe(form.EffectiveAppName);
        Names.IsValid(page.EffectiveAppName).ShouldBeTrue(page.EffectiveAppName);
        page.FormerAppName.ShouldBe("deployify-preview-feature-login");
    }

    [Fact]
    public void AnExplicitName_IsUsedAsItIs() => For("prod", "shop").EffectiveAppName.ShouldBe("shop");
}
