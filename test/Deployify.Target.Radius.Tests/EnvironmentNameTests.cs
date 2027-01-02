using System.Text.Json;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Radius.Tests;

/// <summary>What the target deploys is named after the environment, never after a made-up one.</summary>
public sealed class EnvironmentNameTests
{
    private static RadiusTargetConfig Read(RadiusTargetConfig settings, string? environment) => RadiusTargetConfig.From(new EnvironmentConfig
    {
        Name = environment,
        TargetConfig = { [RadiusTargetConfig.Key] = JsonSerializer.SerializeToElement(settings, TargetConfigJsonOptions.Default) }
    });

    [Fact]
    public void Names_ComeFromTheEnvironment_UnlessSet()
    {
        Read(new RadiusTargetConfig(), "staging").EffectiveApplicationName.ShouldBe("deployify-staging");
        Read(new RadiusTargetConfig { ApplicationName = "live" }, "staging").EffectiveApplicationName.ShouldBe("live");
    }

    [Fact]
    public void WithoutAName_ItStops_InsteadOfSharingOne()
    {
        var ex = Should.Throw<MissingEnvironmentNameException>(() => Read(new RadiusTargetConfig(), null).EffectiveApplicationName);

        ex.Message.ShouldContain("TargetConfig.radius.ApplicationName");
        Read(new RadiusTargetConfig { ApplicationName = "live" }, null).EffectiveApplicationName.ShouldBe("live");
    }
}
