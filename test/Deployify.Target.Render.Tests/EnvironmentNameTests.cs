using System.Text.Json;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Render.Tests;

/// <summary>What the target deploys is named after the environment, never after a made-up one.</summary>
public sealed class EnvironmentNameTests
{
    private static RenderTargetConfig Read(RenderTargetConfig settings, string? environment) => RenderTargetConfig.From(new EnvironmentConfig
    {
        Name = environment,
        TargetConfig = { [RenderTargetConfig.Key] = JsonSerializer.SerializeToElement(settings, TargetConfigJsonOptions.Default) }
    });

    [Fact]
    public void Names_ComeFromTheEnvironment_UnlessSet()
    {
        Read(new RenderTargetConfig { Project = "shop" }, "staging").EffectivePrefix.ShouldBe("shop-staging-");
        Read(new RenderTargetConfig { Project = "shop", Environment = "live" }, "staging").EffectivePrefix.ShouldBe("shop-live-");
    }

    [Fact]
    public void WithoutAName_ItStops_InsteadOfSharingOne()
    {
        var ex = Should.Throw<MissingEnvironmentNameException>(() => Read(new RenderTargetConfig { Project = "shop" }, null).EffectivePrefix);

        ex.Message.ShouldContain("TargetConfig.render.Environment");
        Read(new RenderTargetConfig { Project = "shop", Environment = "live" }, null).EffectivePrefix.ShouldBe("shop-live-");
    }
}
