using System;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

public sealed class NomadUpdateSettingsTests
{
    private const long Second = 1_000_000_000;

    [Fact]
    public void Defaults_AreThoseJobsAlwaysHad()
        => new NomadUpdateSettings().ToNanoseconds().ShouldBe((30 * Second, 600 * Second, 900 * Second));

    [Fact]
    public void ProgressDeadline_OfZero_TurnsItOff()
        => new NomadUpdateSettings { ProgressDeadline = "0" }.ToNanoseconds().ProgressDeadline.ShouldBe(0);

    [Theory]
    [InlineData("10", "10m", "15m", "update.minHealthyTime")]
    [InlineData("30s", "", "15m", "update.healthyDeadline")]
    [InlineData("-1s", "10m", "15m", "update.minHealthyTime")]
    [InlineData("30s", "0", "15m", "update.healthyDeadline")]
    [InlineData("10m", "10m", "15m", "update.minHealthyTime")]
    [InlineData("30s", "15m", "15m", "update.progressDeadline")]
    public void Timings_NomadWouldTurnDown_NameTheSetting(string min, string healthy, string progress, string setting)
        => Should.Throw<FormatException>(() =>
                new NomadUpdateSettings { MinHealthyTime = min, HealthyDeadline = healthy, ProgressDeadline = progress }.ToNanoseconds())
            .Message.ShouldStartWith(setting);
}
