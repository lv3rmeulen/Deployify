using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Plan and diff against a fake Nomad HTTP API.</summary>
public sealed class NomadPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NomadDeploymentTarget Target()
        => new(new JobGenerator(NullLogger<JobGenerator>.Instance), Substitute.For<IPublisher>(),
            NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);

    [Theory]
    [InlineData("running")]
    [InlineData("dead")]
    public async Task Plan_AJobOfTheSameNameThatDeployifyDidntCreate_IsUnknown_AndNotPlannedOver(string status)
    {
        using var nomad = new FakeNomad(meta: "{\"team\":\"billing\"}", jobStatus: status);
        using var dir = new TempDir();

        var plan = await Target().PlanAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(nomad.Address), dir.Path, Ct);

        plan.ToCreate.ShouldBeEmpty();
        plan.ToUpdate.ShouldBeEmpty();
        plan.ToDelete.ShouldBeEmpty();
        plan.Unknown.ShouldHaveSingleItem().Reason.ShouldContain("Deployify didn't create");
        nomad.LastPlanBody.ShouldBeNull();
    }

    [Theory]
    [InlineData(0, false, "service", true)]
    [InlineData(1, false, "service", false)] // everything it ran has failed
    [InlineData(0, true, "service", false)]
    [InlineData(0, false, "batch", false)] // a run-once job that ended
    public async Task Plan_ADeadJob_ExistsWhenItsCountIsZero(int count, bool stop, string type, bool exists)
    {
        using var nomad = new FakeNomad(jobStatus: "dead", jobDetail:
            $$"""{ "ID": "api", "Type": "{{type}}", "Status": "dead", "TaskGroups": [ { "Name": "api", "Count": {{count}} } ] }""", stop: stop);
        using var dir = new TempDir();

        var plan = await Target().PlanAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(nomad.Address), dir.Path, Ct);

        plan.Unchanged.ShouldBe(exists ? ["api"] : []);
        plan.ToCreate.ShouldBe(exists ? [] : ["api"]);
    }

    [Fact]
    public async Task Plan_JobWhosePlanCallFails_IsUnknownWithReason_NotUpdate()
    {
        using var nomad = new FakeNomad(planStatus: 500, planBody: "rpc error: permission denied");
        using var dir = new TempDir();

        var plan = await Target().PlanAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(nomad.Address), dir.Path, Ct);

        plan.ToUpdate.ShouldBeEmpty();
        plan.Unchanged.ShouldBeEmpty();
        plan.Unknown.ShouldHaveSingleItem().ServiceName.ShouldBe("api");
        plan.Unknown[0].Reason.ShouldContain("permission denied");
        plan.IsUpToDate.ShouldBeFalse();
    }

    [Fact]
    public async Task Plan_WhenNomadCantBeReached_ReportsEveryServiceAsUnknown_NotAsNew()
    {
        using var dir = new TempDir();
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0))
        {
            l.Start();
            port = ((IPEndPoint)l.LocalEndpoint).Port;
        }

        var plan = await Target().PlanAsync(Fixtures.SimpleManifest(), Fixtures.NomadConfig($"http://127.0.0.1:{port}"), dir.Path, Ct);

        plan.ToCreate.ShouldBeEmpty();
        plan.ToDelete.ShouldBeEmpty();
        plan.Unknown.Select(u => u.ServiceName).Order().ShouldBe(["api", "redis", "worker"]);
        plan.Unknown.ShouldAllBe(u => u.Reason!.StartsWith($"could not reach Nomad at http://127.0.0.1:{port}"));
        plan.IsUpToDate.ShouldBeFalse();
    }

    [Theory]
    [InlineData("None", DiffKind.Unchanged)]
    [InlineData("Edited", DiffKind.Changed)]
    public async Task PlanAndDiff_UseNomadsDiffType_AndAgree(string diffType, DiffKind expected)
    {
        using var nomad = new FakeNomad(planBody: $"{{\"Diff\":{{\"Type\":\"{diffType}\"}}}}");
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig(nomad.Address);

        var diff = await Target().DiffAsync(Fixtures.SingleService("api"), config, dir.Path, Ct);
        var plan = await Target().PlanAsync(Fixtures.SingleService("api"), config, dir.Path, Ct);

        diff.ShouldHaveSingleItem().Kind.ShouldBe(expected);
        (expected == DiffKind.Unchanged ? plan.Unchanged : plan.ToUpdate).ShouldBe(["api"]);
    }

    [Fact]
    public async Task Plan_ManagedJobMissingFromManifest_IsDeleted_NewServiceIsCreated()
    {
        using var nomad = new FakeNomad(runningJob: "old");
        using var dir = new TempDir();

        var plan = await Target().PlanAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(nomad.Address), dir.Path, Ct);

        plan.ToCreate.ShouldBe(["api"]);
        plan.ToDelete.ShouldBe(["old"]);
    }

    [Fact]
    public async Task Plan_SendsTheJobFile_AsAJobPlanRequest()
    {
        using var nomad = new FakeNomad();
        using var dir = new TempDir();

        await Target().PlanAsync(Fixtures.SingleService("api"), Fixtures.NomadConfig(nomad.Address), dir.Path, Ct);

        var body = System.Text.Json.Nodes.JsonNode.Parse(nomad.LastPlanBody.ShouldNotBeNull())!;
        ((bool?)body["Diff"]).ShouldBe(true);
        ((string?)body["Job"]!["ID"]).ShouldBe("api");
        ((string?)body["Job"]!["TaskGroups"]![0]!["Tasks"]![0]!["Driver"]).ShouldBe("docker");
        System.IO.File.Exists(System.IO.Path.Combine(dir.Path, "api.nomad.json")).ShouldBeTrue();
    }

    /// <summary>Just enough of the Nomad API for plan: list jobs and plan a job.</summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();

        public FakeNomad(string runningJob = "api", int planStatus = 200, string planBody = "{\"Diff\":{\"Type\":\"None\"}}",
            string meta = "{\"deployify-managed\":\"true\"}", string jobStatus = "running",
            string? jobDetail = null, bool stop = false)
        {
            var port = FreePort();
            Address = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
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

                    var path = ctx.Request.Url!.AbsolutePath;
                    if (path == "/v1/job/api/plan")
                    {
                        using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
                        LastPlanBody = await reader.ReadToEndAsync();
                    }

                    var (status, body) = path switch
                    {
                        "/v1/jobs" when ctx.Request.HttpMethod == "GET" =>
                            (200, $"[{{\"ID\":\"{runningJob}\",\"Status\":\"{jobStatus}\",\"Stop\":{(stop ? "true" : "false")},\"Meta\":{meta}}}]"),
                        "/v1/job/api/plan" => (planStatus, planBody),
                        "/v1/job/api" when jobDetail is not null => (200, jobDetail),
                        _ => (404, "not found")
                    };
                    var bytes = Encoding.UTF8.GetBytes(body);
                    ctx.Response.StatusCode = status;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            });
        }

        public string Address { get; }

        /// <summary>The body of the last plan request.</summary>
        public string? LastPlanBody { get; private set; }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Close();
        }

        private static int FreePort()
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
    }
}
