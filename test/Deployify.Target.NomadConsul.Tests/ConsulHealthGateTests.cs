using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

/// <summary>
/// The Consul half of the health gate: a version is healthy only once every one of its own running
/// allocations passes the service's Consul check; the old version's instances don't count.
/// </summary>
public sealed class ConsulHealthGateTests
{
    private static readonly HealthObservation NomadHealthy = HealthObservation.Healthy("2/2 allocation(s) healthy");

    private const string Allocations = """
        [
          { "ID": "old-1111", "JobVersion": 3, "ClientStatus": "running", "DesiredStatus": "run" },
          { "ID": "new-2222", "JobVersion": 4, "ClientStatus": "running", "DesiredStatus": "run" },
          { "ID": "new-3333", "JobVersion": 4, "ClientStatus": "running", "DesiredStatus": "run" },
          { "ID": "new-4444", "JobVersion": 4, "ClientStatus": "complete", "DesiredStatus": "stop" }
        ]
        """;

    private static ConsulInstance Instance(string alloc, bool passing)
        => new($"_nomad-task-{alloc}-group-api-api-8080", passing);

    [Fact]
    public void RunningAllocations_AreThoseOfTheVersion_ThatRun()
        => ConsulHealthGate.RunningAllocations(Allocations, 4).ShouldBe(["new-2222", "new-3333"]);

    [Fact]
    public void OldInstancesPassing_DontMakeTheNewVersionHealthy()
    {
        var observation = ConsulHealthGate.Evaluate(NomadHealthy, ["new-2222", "new-3333"],
            [Instance("old-1111", true), Instance("new-2222", true), Instance("new-3333", false)], "api");

        observation.State.ShouldBe(HealthState.Progressing);
        observation.Detail.ShouldNotBeNull().ShouldContain("1/2 allocation(s) of the new version passing api's Consul check");
    }

    [Fact]
    public void EveryNewAllocationPassing_IsHealthy()
        => ConsulHealthGate.Evaluate(NomadHealthy, ["new-2222", "new-3333"],
            [Instance("new-2222", true), Instance("new-3333", true)], "api").ShouldBe(NomadHealthy);

    [Fact]
    public void ANewAllocationNotYetInConsul_IsNotHealthyYet()
        => ConsulHealthGate.Evaluate(NomadHealthy, ["new-2222"], [Instance("old-1111", true)], "api")
            .State.ShouldBe(HealthState.Progressing);

    [Fact]
    public void RegistersCheck_ReadsTheJob()
    {
        const string withCheck = """{"TaskGroups":[{"Services":[{"Name":"api","Checks":[{"Type":"tcp"}]},{"Name":"api-metrics","Checks":null}]}]}""";
        const string without = """{"TaskGroups":[{"Services":[{"Name":"api","Checks":null}]}]}""";

        ConsulHealthGate.RegistersCheck(withCheck, "api").ShouldBeTrue();
        ConsulHealthGate.RegistersCheck(withCheck, "api-metrics").ShouldBeFalse();
        ConsulHealthGate.RegistersCheck(without, "api").ShouldBeFalse();
    }

    // ── Reading Consul ────────────────────────────────────────────────────────

    [Fact]
    public async Task Instances_ComeFromTheConfiguredNamespaceAndDatacenter_WithEveryCheckCounted()
    {
        using var consul = new FakeConsul(200, """
            [
              { "Service": { "ID": "a" }, "Checks": [ { "Status": "passing" }, { "Status": "passing" } ] },
              { "Service": { "ID": "b" }, "Checks": [ { "Status": "passing" }, { "Status": "critical" } ] }
            ]
            """);
        using var client = new ConsulClient(consul.Address, null, NullLogger.Instance);

        var instances = await client.GetServiceInstancesAsync("api", "team-a", "eu-1", TestContext.Current.CancellationToken);

        instances.ShouldBe([new ConsulInstance("a", true), new ConsulInstance("b", false)]);
        consul.LastRequest.ShouldBe("/v1/health/service/api?ns=team-a&dc=eu-1");
    }

    [Fact]
    public async Task ATokenConsulTurnsDown_IsReported_NotTakenForUnhealthy()
    {
        using var consul = new FakeConsul(403, "Permission denied");
        using var client = new ConsulClient(consul.Address, null, NullLogger.Instance);

        var ex = await Should.ThrowAsync<HttpRequestException>(() =>
            client.GetServiceInstancesAsync("api", null, null, TestContext.Current.CancellationToken));

        ex.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        ex.Message.ShouldContain("Permission denied");
        consul.LastRequest.ShouldBe("/v1/health/service/api");
    }

    /// <summary>Answers every request with one status and body, and remembers the last path and query.</summary>
    private sealed class FakeConsul : IDisposable
    {
        private readonly HttpListener _listener = new();

        public string Address { get; }
        public string? LastRequest { get; private set; }

        public FakeConsul(int status, string body)
        {
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                Address = $"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}";
            }

            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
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

                    LastRequest = ctx.Request.Url!.PathAndQuery;
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Close();
    }
}
