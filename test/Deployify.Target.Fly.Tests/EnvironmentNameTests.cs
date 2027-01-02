using System.Text.Json;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Fly.Tests;

/// <summary>What the target deploys is named after the environment, never after a made-up one.</summary>
public sealed class EnvironmentNameTests
{
    private static FlyTargetConfig Read(FlyTargetConfig settings, string? environment) => FlyTargetConfig.From(new EnvironmentConfig
    {
        Name = environment,
        TargetConfig = { [FlyTargetConfig.Key] = JsonSerializer.SerializeToElement(settings, TargetConfigJsonOptions.Default) }
    });

    [Fact]
    public void Names_ComeFromTheEnvironment_UnlessSet()
    {
        Read(new FlyTargetConfig { Project = "shop" }, "staging").EffectivePrefix.ShouldBe("shop-staging-");
        Read(new FlyTargetConfig { Project = "shop", Environment = "live" }, "staging").EffectivePrefix.ShouldBe("shop-live-");
    }

    [Fact]
    public void WithoutAName_ItStops_InsteadOfSharingOne()
    {
        var ex = Should.Throw<MissingEnvironmentNameException>(() => Read(new FlyTargetConfig { Project = "shop" }, null).EffectivePrefix);

        ex.Message.ShouldContain("TargetConfig.fly.Environment");
        Read(new FlyTargetConfig { Project = "shop", Environment = "live" }, null).EffectivePrefix.ShouldBe("shop-live-");
    }
}
