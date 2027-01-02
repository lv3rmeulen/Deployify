using System;
using System.Net;
using System.Net.Sockets;

namespace Deployify.Tests.Shared;

/// <summary>Starts the listener of a fake HTTP API on a loopback port of its own.</summary>
internal static class FakeHttpServer
{
    private const int MaxAttempts = 20;

    /// <summary>
    /// A started listener, and its address without a trailing slash. HttpListener can't pick a port
    /// itself, and a free port can be taken between finding it and listening on it, by a fake in a
    /// test class that runs in parallel. So when starting fails, it tries another port.
    /// </summary>
    /// <param name="address">Where the listener listens, such as <c>http://127.0.0.1:41141</c>.</param>
    /// <param name="findPort">Finds the port to try; by default, one that is free now.</param>
    public static HttpListener Start(out string address, Func<int>? findPort = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            address = $"http://127.0.0.1:{(findPort ?? FreePort)()}";
            var listener = new HttpListener(); // a new one each time: a listener that failed to start is closed
            listener.Prefixes.Add(address + "/");
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (attempt < MaxAttempts)
            {
                listener.Close();
            }
        }
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}
