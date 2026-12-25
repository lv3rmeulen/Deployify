using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>A run-once job that becomes a service: Nomad has its last run as a batch job under the same name.</summary>
public sealed class NomadJobToServiceTests : IDisposable
{
    private const string LastRun = """{"ID":"api","Type":"batch","Meta":{"deployify-job":"api","deployify-run":"20261212-150405-1"}}""";

    private readonly FakeNomad _nomad = new();
    private readonly TempDir _dir = new();
    private readonly AspireManifest _manifest = Fixtures.SingleService("api");
    private readonly NomadDeploymentTarget _target = new(new JobGenerator(NullLogger<JobGenerator>.Instance),
        Substitute.For<IPublisher>(), NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private EnvironmentConfig Config => Fixtures.NomadConfig(_nomad.Address);

    [Theory]
    [InlineData("dead")]
    [InlineData("pending")]
    public async Task Apply_RemovesTheEndedRun_AndRegistersTheService(string status)
    {
        _nomad.Register(LastRun, version: 4, status);
        await _target.GenerateAsync(_manifest, Config, _dir.Path, Ct);

        var result = (await _target.ApplyAsync(_manifest, Config, _dir.Path, Ct)).ShouldHaveSingleItem();

        result.Error.ShouldBeNull();
        result.Success.ShouldBeTrue();
        _nomad.Type.ShouldBe("service");
        _nomad.Purges.ShouldBe(1);
    }

    [Fact]
    public async Task Apply_DoesntStopARunThatIsStillGoing_NorDoesTheRollback()
    {
        _nomad.Register(LastRun, version: 4, "running");
        await _target.GenerateAsync(_manifest, Config, _dir.Path, Ct);
        var before = await _target.CaptureAsync(_manifest, Config, "api", Ct);

        var result = await _target.ApplyServiceAsync(_manifest, Config, _dir.Path, "api", Ct);
        await _target.RestoreAsync(Config, before, Ct);

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("still running as a run-once job");
        _nomad.Type.ShouldBe("batch");
        _nomad.Stops.ShouldBe(0);
        _nomad.Purges.ShouldBe(0);
    }

    [Theory]
    [InlineData(0)] // the version the new service gets as well
    [InlineData(4)]
    public async Task ARollback_StopsTheNewService_InsteadOfGoingBackToTheRun(long runVersion)
    {
        _nomad.Register(LastRun, runVersion, "dead");
        await _target.GenerateAsync(_manifest, Config, _dir.Path, Ct);

        var before = await _target.CaptureAsync(_manifest, Config, "api", Ct);
        (await _target.ApplyServiceAsync(_manifest, Config, _dir.Path, "api", Ct)).Success.ShouldBeTrue();
        var restored = await _target.RestoreAsync(Config, before, Ct);

        before.Existed.ShouldBeFalse();
        restored.ShouldBeNull();
        _nomad.Type.ShouldBe("service");
        _nomad.Stops.ShouldBe(1);
    }

    [Fact]
    public async Task Apply_LeavesABatchJobThatDeployifyDidntCreate_Alone()
    {
        _nomad.Register("""{"ID":"api","Type":"batch","Meta":{"team":"billing"}}""", version: 1, "dead");
        await _target.GenerateAsync(_manifest, Config, _dir.Path, Ct);

        var result = (await _target.ApplyAsync(_manifest, Config, _dir.Path, Ct)).ShouldHaveSingleItem();

        result.Success.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("Deployify didn't create");
        _nomad.Purges.ShouldBe(0);
    }

    [Fact]
    public async Task Apply_OfARunningService_PurgesNothing()
    {
        await _target.GenerateAsync(_manifest, Config, _dir.Path, Ct);
        await _target.ApplyAsync(_manifest, Config, _dir.Path, Ct);

        (await _target.ApplyAsync(_manifest, Config, _dir.Path, Ct)).ShouldHaveSingleItem().Success.ShouldBeTrue();

        _nomad.Purges.ShouldBe(0);
    }

    public void Dispose()
    {
        _nomad.Dispose();
        _dir.Dispose();
    }

    /// <summary>
    /// Nomad's API for one job, <c>api</c>. Like Nomad, it refuses to change a job's type, and a purge
    /// takes the job's versions with it.
    /// </summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly object _gate = new();
        private readonly Dictionary<long, string> _versions = [];
        private JsonObject? _job;

        public FakeNomad()
        {
            using (var l = new TcpListener(IPAddress.Loopback, 0))
            {
                l.Start();
                Address = $"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}";
            }

            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Address { get; }
        public int Stops { get; private set; }
        public int Purges { get; private set; }
        public string? Type => (string?)_job?["Type"];

        public void Register(string job, long version, string status)
        {
            _job = JsonNode.Parse(job)!.AsObject();
            _job["Version"] = version;
            _job["Status"] = status;
            _versions[version] = job;
        }

        private (int, string) Handle(string method, string path, bool purge, string body)
        {
            switch (method, path)
            {
                case ("GET", "/v1/job/api"):
                    return _job is null ? (404, "job not found") : (200, _job.ToJsonString());
                case ("GET", "/v1/job/api/deployments"):
                    return (200, "[]");
                case ("POST", "/v1/jobs"):
                    var submitted = JsonNode.Parse(body)!["Job"]!.AsObject();
                    if (_job is not null && Type != (string?)submitted["Type"])
                    {
                        return (500, $"cannot update job from type \"{Type}\" to \"{submitted["Type"]}\"");
                    }

                    Register(submitted.ToJsonString(), _job is null ? 0 : (long)_job["Version"]! + 1, "running");
                    return (200, "{\"EvalID\":\"e1\"}");
                case ("POST", "/v1/job/api/revert"):
                    var to = JsonNode.Parse(body)!.AsObject().First(p => p.Key.Equals("JobVersion", StringComparison.OrdinalIgnoreCase));
                    if (!_versions.TryGetValue((long)to.Value!, out var old))
                    {
                        return (500, "job version not found");
                    }

                    Register(old, (long)_job!["Version"]! + 1, "running");
                    return (200, "{\"EvalID\":\"e2\"}");
                case ("DELETE", "/v1/job/api") when purge:
                    Purges++;
                    _job = null;
                    _versions.Clear();
                    return (200, "{\"EvalID\":\"e3\"}");
                case ("DELETE", "/v1/job/api"):
                    Stops++;
                    _job!["Stop"] = true;
                    return (200, "{\"EvalID\":\"e4\"}");
                default:
                    return (404, "not found");
            }
        }

        private async Task LoopAsync()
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

                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                int status;
                string response;
                lock (_gate)
                {
                    try
                    {
                        (status, response) = Handle(ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath,
                            ctx.Request.QueryString["purge"] == "true", body);
                    }
                    catch (Exception ex)
                    {
                        (status, response) = (500, ex.ToString());
                    }
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
