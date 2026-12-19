using System;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

public sealed class HealthCheckTypesTests
{
    [Theory]
    [InlineData("tcp", "tcp")]
    [InlineData("HTTP", "http")]
    [InlineData(" none ", "none")]
    [InlineData(null, "tcp")]
    [InlineData("", "tcp")]
    public void KnownTypes_AreRead_InAnyCase(string? value, string expected)
        => HealthCheckTypes.Parse(value).ShouldBe(expected);

    [Theory]
    [InlineData("htpp")]
    [InlineData("grpc")]
    [InlineData("https")]
    public void AnythingElse_IsAnError_NotATcpCheck(string value)
        => Should.Throw<FormatException>(() => HealthCheckTypes.Parse(value)).Message
            .ShouldBe($"healthCheckType must be tcp, http or none, not '{value}'.");
}
