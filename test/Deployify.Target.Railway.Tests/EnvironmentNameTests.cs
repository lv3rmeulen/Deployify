using System.Text.Json;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Railway.Tests;

/// <summary>What the target deploys is named after the environment, never after a made-up one.</summary>
public sealed class EnvironmentNameTests
{
    private static RailwayTargetConfig Read(RailwayTargetConfig settings, string? environment) => RailwayTargetConfig.From(new EnvironmentConfig
    {
        Name = environment,
        TargetConfig = { [RailwayTargetConfig.Key] = JsonSerializer.SerializeToElement(settings, TargetConfigJsonOptions.Default) }
    });

    [Fact]
    public void Names_ComeFromTheEnvironment_UnlessSet()
    {
        Read(new RailwayTargetConfig(), "staging").EffectiveEnvironment.ShouldBe("staging");
        Read(new RailwayTargetConfig { Environment = "live" }, "staging").EffectiveEnvironment.ShouldBe("live");
    }

    [Fact]
    public void WithoutAName_ItStops_InsteadOfSharingOne()
    {
        var ex = Should.Throw<MissingEnvironmentNameException>(() => Read(new RailwayTargetConfig(), null).EffectiveEnvironment);

        ex.Message.ShouldContain("TargetConfig.railway.Environment");
        Read(new RailwayTargetConfig { Environment = "live" }, null).EffectiveEnvironment.ShouldBe("live");
    }
}
