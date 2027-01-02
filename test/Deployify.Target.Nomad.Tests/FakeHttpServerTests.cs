using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

public sealed class FakeHttpServerTests
{
    [Fact]
    public void Start_WhenAnotherFakeTookThePort_TriesAnother()
    {
        using var first = FakeHttpServer.Start(out var taken);
        var ports = new Queue<int>([new Uri(taken).Port, FreePort(), FreePort(), FreePort()]);

        using var second = FakeHttpServer.Start(out var address, ports.Dequeue);

        second.IsListening.ShouldBeTrue();
        address.ShouldNotBe(taken);
    }

    [Fact]
    public void Start_WhenNoPortWorks_Fails()
    {
        using var first = FakeHttpServer.Start(out var taken);

        Should.Throw<HttpListenerException>(() => FakeHttpServer.Start(out _, () => new Uri(taken).Port));
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
