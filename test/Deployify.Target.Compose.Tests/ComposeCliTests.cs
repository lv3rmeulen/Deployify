using System;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>Which Compose runs, and what an old one can't do (#20).</summary>
public sealed class ComposeCliTests
{
    [Theory]
    [InlineData("2.32.4\n", "2.32.4")]
    [InlineData("v2.24.4", "2.24.4")]
    [InlineData("1.29.2", "1.29.2")]
    [InlineData("2.18", "2.18.0")]
    public void ParseVersion_ReadsVersionShort(string output, string version)
        => ComposeCli.ParseVersion(output).ShouldBe(Version.Parse(version));

    [Fact]
    public void ParseVersion_WithoutAVersion_IsNull() => ComposeCli.ParseVersion("").ShouldBeNull();

    [Fact]
    public async Task ThePlugin_IsPreferred_WithItsVersion()
    {
        var fake = new FakeProcessRunner().When(["compose", "version", "--short"], new ProcessResult(0, "2.32.4\n", ""));

        var cli = await ComposeRunner.DetectCliAsync(fake, TestContext.Current.CancellationToken);

        cli.ShouldBe(new ComposeCli("docker", IsPlugin: true, new Version(2, 32, 4)));
        cli!.Warnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ComposeV1_IsFound_AndDeprecated()
    {
        var fake = new FakeProcessRunner { Missing = { "docker" } }
            .When(["version", "--short"], new ProcessResult(0, "1.29.2\n", ""));

        var cli = await ComposeRunner.DetectCliAsync(fake, TestContext.Current.CancellationToken);

        cli!.FileName.ShouldBe("docker-compose");
        cli.IsV1.ShouldBeTrue();
        cli.Warnings().ShouldHaveSingleItem().ShouldContain("Docker Compose v1 (1.29.2) is deprecated");
    }

    /// <summary>A standalone Compose v2 binary is fine: only v1 is deprecated.</summary>
    [Fact]
    public void AStandaloneV2_HasNoWarning()
        => new ComposeCli("docker-compose", IsPlugin: false, new Version(2, 32, 4)).Warnings().ShouldBeEmpty();

    [Theory]
    [InlineData("2.17.0", "has no 'up --dry-run'")]
    [InlineData("2.20.2", "can't run a rollback that restores a service's environment")]
    public void AnOldPlugin_SaysWhatItCantDo(string version, string warning)
        => new ComposeCli("docker", IsPlugin: true, Version.Parse(version)).Warnings().ShouldHaveSingleItem().ShouldContain(warning);

    [Fact]
    public void AnUnknownVersion_HasNoWarning() => new ComposeCli("docker", IsPlugin: true, null).Warnings().ShouldBeEmpty();
}
