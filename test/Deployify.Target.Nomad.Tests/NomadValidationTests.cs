using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Validating job files with Nomad's validation API, and what happens when Nomad can't answer.</summary>
public sealed class NomadValidationTests
{
    [Fact]
    public async Task WhenNomadCantBeReached_NoJobPassesAsValid()
    {
        using var dir = new TempDir();
        var paths = await JobFilesAsync(dir.Path, "api", "worker");
        var address = $"http://127.0.0.1:{ClosedPort()}";
        using var client = new NomadClient(address, null, NullLogger<NomadClient>.Instance);

        var results = await NomadValidation.ValidateAsync(client, address, paths, TestContext.Current.CancellationToken);

        results.Count.ShouldBe(2);
        results.ShouldAllBe(r => !r.IsValid);
        results.ShouldAllBe(r => r.Errors.Single().StartsWith($"could not validate with Nomad at {address}"));
    }

    [Fact]
    public async Task AJobNomadTurnsDown_FailsAlone_AndTheOthersAreStillChecked()
    {
        using var nomad = new FakeNomad();
        using var dir = new TempDir();
        var paths = await JobFilesAsync(dir.Path, "bad", "api", "worker");
        using var client = new NomadClient(nomad.Address, null, NullLogger<NomadClient>.Instance);

        var results = await NomadValidation.ValidateAsync(client, nomad.Address, paths, TestContext.Current.CancellationToken);

        results[0].Errors.Single().ShouldContain("400");
        results[1].IsValid.ShouldBeTrue();
        results[2].Errors.ShouldBe(["Task group worker has no tasks"]);
        nomad.Validated.ShouldBe(["bad", "api", "worker"]);
    }

    private static async Task<List<string>> JobFilesAsync(string dir, params string[] ids)
    {
        var paths = new List<string>();
        foreach (var id in ids)
        {
            var path = Path.Combine(dir, $"{id}.nomad.json");
            await File.WriteAllTextAsync(path, $"{{\"Job\":{{\"ID\":\"{id}\",\"Name\":\"{id}\"}}}}", TestContext.Current.CancellationToken);
            paths.Add(path);
        }

        return paths;
    }

    private static int ClosedPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    /// <summary>Nomad's validation API: "bad" is turned down with a 400, "worker" has a validation error.</summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();

        public FakeNomad()
        {
            Address = $"http://127.0.0.1:{ClosedPort()}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Address { get; }
        public List<string> Validated { get; } = [];

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch
                {
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream);
                var id = JsonDocument.Parse(await reader.ReadToEndAsync()).RootElement.GetProperty("Job").GetProperty("ID").GetString()!;
                lock (Validated)
                {
                    Validated.Add(id);
                }

                var (status, body) = id switch
                {
                    "bad" => (400, "json: cannot unmarshal"),
                    "worker" => (200, "{\"ValidationErrors\":[\"Task group worker has no tasks\"]}"),
                    _ => (200, "{\"ValidationErrors\":null}")
                };
                var bytes = Encoding.UTF8.GetBytes(body);
                ctx.Response.StatusCode = status;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
