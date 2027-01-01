using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

public sealed class DaprEndpointTests
{
    private static AspireBinding Binding(string scheme, int port, string transport)
        => new() { Scheme = scheme, Protocol = "tcp", Transport = transport, TargetPort = port };

    private static DaprEndpoint For(string? protocol, int? appPort, params AspireBinding[] bindings)
    {
        var resource = new AspireResource
        {
            Type = "project.v0",
            Bindings = bindings.Select((b, i) => (b, i)).ToDictionary(x => $"b{x.i}", x => x.b),
            Annotations = new Dictionary<string, string> { [DaprConstants.EnabledAnnotation] = "true" }
        };
        if (protocol is not null)
        {
            resource.Annotations[DaprConstants.AppProtocolAnnotation] = protocol;
        }

        if (appPort is { } port)
        {
            resource.Annotations[DaprConstants.AppPortAnnotation] = port.ToString(CultureInfo.InvariantCulture);
        }

        return DaprEndpoint.For(resource, label => resource.Bindings[label].ContainerPort!.Value);
    }

    private static readonly AspireBinding s_http = Binding("http", 8080, "http");
    private static readonly AspireBinding s_https = Binding("https", 8443, "http");
    private static readonly AspireBinding s_grpc = Binding("http", 5000, "http2");

    [Theory]
    [InlineData(null, 8080, null)]
    [InlineData("", 8080, null)]
    [InlineData("http", 8080, null)]
    [InlineData("GRPC", 5000, "grpc")]
    [InlineData("grpcs", 5000, "grpcs")]
    [InlineData("h2c", 5000, "h2c")]
    [InlineData("https", 8443, "https")]
    public void TheProtocol_PicksTheEndpoint(string? protocol, int port, string? expected)
        => For(protocol, null, s_http, s_https, s_grpc).ShouldBe(new DaprEndpoint(port, expected));

    [Fact]
    public void AnHttp2Endpoint_MeansGrpc_UnlessTheProtocolSaysOtherwise()
    {
        For(null, null, s_grpc).ShouldBe(new DaprEndpoint(5000, "grpc"));
        For("http", null, s_grpc).ShouldBe(new DaprEndpoint(5000, null));
    }

    [Fact]
    public void TheAppPort_PicksTheEndpoint_AlsoATcpOne()
    {
        For(null, 5000, s_http, s_grpc).ShouldBe(new DaprEndpoint(5000, "grpc"));
        For("grpc", 7000, s_http, Binding("tcp", 7000, "tcp")).ShouldBe(new DaprEndpoint(7000, "grpc"));
    }

    [Fact]
    public void ALaunchProfilesAppPort_IsNotUsed_WhenTheAppHasAnHttpEndpoint()
    {
        For(null, 5123, s_http).ShouldBe(new DaprEndpoint(8080, null));
        For(null, 5123).ShouldBe(new DaprEndpoint(5123, null));
        For(null, null).ShouldBe(new DaprEndpoint(null, null));
    }
}
