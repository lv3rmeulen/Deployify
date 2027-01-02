using System.Text.Json;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.DigitalOcean.Tests;

/// <summary>What the target deploys is named after the environment, never after a made-up one.</summary>
public sealed class EnvironmentNameTests
{
    private static DoTargetConfig Read(DoTargetConfig settings, string? environment) => DoTargetConfig.From(new EnvironmentConfig
    {
        Name = environment,
        TargetConfig = { [DoTargetConfig.Key] = JsonSerializer.SerializeToElement(settings, TargetConfigJsonOptions.Default) }
    });

    [Fact]
    public void Names_ComeFromTheEnvironment_UnlessSet()
    {
        Read(new DoTargetConfig(), "staging").EffectiveAppName.ShouldBe("deployify-staging");
        Read(new DoTargetConfig { AppName = "live" }, "staging").EffectiveAppName.ShouldBe("live");
    }

    [Fact]
    public void WithoutAName_ItStops_InsteadOfSharingOne()
    {
        var ex = Should.Throw<MissingEnvironmentNameException>(() => Read(new DoTargetConfig(), null).EffectiveAppName);

        ex.Message.ShouldContain("TargetConfig.digitalocean.AppName");
        Read(new DoTargetConfig { AppName = "live" }, null).EffectiveAppName.ShouldBe("live");
    }
}
