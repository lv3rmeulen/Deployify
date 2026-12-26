using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using System.Linq;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Run-once jobs as Nomad batch jobs.</summary>
public sealed class NomadJobRunTests
{
    private static JsonObject ServiceJob() => JsonNode.Parse("""
        {
          "ID": "migrations", "Name": "migrations", "Type": "service",
          "Meta": { "deployify-managed": "true" },
          "Update": { "MaxParallel": 1 },
          "TaskGroups": [{
            "Name": "migrations", "Count": 3,
            "Update": { "AutoRevert": true },
            "Services": [{ "Name": "migrations", "Checks": [{ "Type": "http" }], "CanaryTags": ["canary"] }],
            "Tasks": [
              { "Name": "daprd", "Lifecycle": { "Hook": "prestart", "Sidecar": true } },
              { "Name": "migrations", "Driver": "docker" }
            ]
          }]
        }
        """)!.AsObject();

    [Fact]
    public void AServiceJob_BecomesAOneShotBatchJob_UnderTheSameId()
    {
        var job = NomadJobRuns.ToBatch(ServiceJob(), "migrations", "20261212-150405");

        job["ID"]!.GetValue<string>().ShouldBe("migrations");
        job["Type"]!.GetValue<string>().ShouldBe("batch");
        job["Update"].ShouldBeNull();
        job["Meta"]!.AsObject().ContainsKey(NomadClient.ManagedMetaKey).ShouldBeFalse();
        job["Meta"]![NomadJobRuns.JobMetaKey]!.GetValue<string>().ShouldBe("migrations");
        job["Meta"]![NomadJobRuns.RunMetaKey]!.GetValue<string>().ShouldBe("20261212-150405");

        var group = job["TaskGroups"]![0]!;
        group["Count"]!.GetValue<int>().ShouldBe(1);
        group["Update"].ShouldBeNull();
        group["RestartPolicy"]!["Attempts"]!.GetValue<int>().ShouldBe(0);
        group["RestartPolicy"]!["Mode"]!.GetValue<string>().ShouldBe("fail");
        group["ReschedulePolicy"]!["Attempts"]!.GetValue<int>().ShouldBe(0);
        var service = group["Services"]![0]!.AsObject();
        service.ContainsKey("Checks").ShouldBeFalse();
        service.ContainsKey("CanaryTags").ShouldBeFalse();
    }

    [Fact]
    public void TheRunsAllocation_IsTheNewestOfItsVersion()
    {
        const string allocations = """
            [
              { "ID": "old", "JobVersion": 3, "CreateIndex": 50, "ClientStatus": "complete" },
              { "ID": "a1", "JobVersion": 4, "CreateIndex": 60, "ClientStatus": "failed",
                "TaskStates": { "migrations": { "Failed": true, "Events": [
                  { "Type": "Started", "DisplayMessage": "Task started by client" },
                  { "Type": "Terminated", "DisplayMessage": "Exit Code: 1" } ] } } }
            ]
            """;

        NomadJobRuns.Latest(allocations, 5).ShouldBeNull();
        var latest = NomadJobRuns.Latest(allocations, 4)!.Value;
        latest.Id.ShouldBe("a1");
        latest.ClientStatus.ShouldBe("failed");
        latest.Reason.ShouldBe("migrations: Terminated: Exit Code: 1");
        NomadJobRuns.Latest(allocations, 3)!.Value.ClientStatus.ShouldBe("complete");
    }

    [Fact]
    public void EveryRun_GetsItsOwnId_EvenInTheSameSecond()
    {
        var now = new DateTimeOffset(2026, 12, 12, 15, 4, 5, TimeSpan.Zero);

        var a = NomadJobRuns.NewRunId(now);
        var b = NomadJobRuns.NewRunId(now);

        a.ShouldStartWith("20261212-150405-");
        b.ShouldStartWith("20261212-150405-");
        a.ShouldNotBe(b);
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("failed", false)]
    public async Task ARun_DeletesItsSecrets_OnceItHasEnded(string outcome, bool success)
    {
        using var nomad = new FakeNomad(outcome);
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "migrations.nomad.json");
        await File.WriteAllTextAsync(path, JobFile, TestContext.Current.CancellationToken);
        using var client = new NomadClient(nomad.Address, null, NullLogger<NomadClient>.Instance);
        var progress = new List<string>();
        var request = new JobRunRequest
        {
            Manifest = new AspireManifest(), Config = new EnvironmentConfig(), OutputDirectory = dir.Path,
            Job = "migrations", OnProgress = progress.Add, Timeout = TimeSpan.FromSeconds(20)
        };
        var now = new DateTimeOffset(2026, 12, 12, 15, 4, 5, TimeSpan.Zero);

        var first = await NomadJobRuns.RunAsync(client, path, "migrations", new Dictionary<string, string> { ["DB"] = "s3cret" },
            request, now, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);
        var second = await NomadJobRuns.RunAsync(client, path, "migrations", new Dictionary<string, string> { ["DB"] = "s3cret" },
            request, now, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        first.Success.ShouldBe(success);
        second.Success.ShouldBe(success);
        // The run read its secrets, which are gone once it has ended.
        nomad.Requests.ShouldContain(r => r.Method == "PUT" && r.Path == "/v1/var/nomad/jobs/migrations");
        nomad.Requests.Count(r => r.Method == "DELETE" && r.Path == "/v1/var/nomad/jobs/migrations").ShouldBe(2);
        nomad.Vars.ShouldBeEmpty();
        progress.ShouldContain("deleted the run's secrets (nomad/jobs/migrations)");
        // Two runs in the same second are two versions, each waited on for its own allocation.
        nomad.RunIds.Count.ShouldBe(2);
        nomad.RunIds.Distinct().Count().ShouldBe(2);
        first.RunId.ShouldBe("migrations v0");
        second.RunId.ShouldBe("migrations v1");
    }

    [Fact]
    public async Task ARun_LeavesAJobOfTheSameNameThatDeployifyDidntCreate_Alone()
    {
        using var nomad = new FakeNomad("complete")
        {
            ExistingJob = """{"ID":"migrations","Type":"service","Meta":{"team":"billing"}}"""
        };
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "migrations.nomad.json");
        await File.WriteAllTextAsync(path, JobFile, TestContext.Current.CancellationToken);
        using var client = new NomadClient(nomad.Address, null, NullLogger<NomadClient>.Instance);
        var request = new JobRunRequest
        {
            Manifest = new AspireManifest(), Config = new EnvironmentConfig(), OutputDirectory = dir.Path,
            Job = "migrations", Timeout = TimeSpan.FromSeconds(20)
        };

        var result = await NomadJobRuns.RunAsync(client, path, "migrations", new Dictionary<string, string>(),
            request, DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken);

        result.Success.ShouldBeFalse();
        result.Detail.ShouldNotBeNull().ShouldContain("Deployify didn't create");
        nomad.Requests.ShouldNotContain(r => r.Method == "DELETE" && r.Path == "/v1/job/migrations");
        nomad.Requests.ShouldNotContain(r => r.Method == "POST" && r.Path == "/v1/jobs");
    }

    public enum Fault
    {
        /// <summary>The connection breaks.</summary>
        Broken,

        /// <summary>The request takes longer than the HTTP client waits, which it reports as a cancellation.</summary>
        TimedOut
    }

    [Theory]
    [InlineData(Fault.Broken)]
    [InlineData(Fault.TimedOut)]
    public async Task ARun_IsStillWaitedFor_WhenRequestsAboutItFail(Fault fault)
    {
        using var nomad = new FakeNomad("complete");
        // The first look at the registered job's version, then two looks at its allocations.
        var registered = false;
        var left = new Dictionary<string, int> { ["/v1/job/migrations"] = 1, ["/v1/job/migrations/allocations"] = 2 };

        var (result, progress) = await RunAsync(nomad, TimeSpan.FromSeconds(20), fault, (method, path) =>
        {
            var fails = registered && method == "GET" && left.GetValueOrDefault(path) > 0;
            registered |= method == "POST" && path == "/v1/jobs";
            left[path] = left.GetValueOrDefault(path) - (fails ? 1 : 0);
            return fails;
        });

        left.Values.ShouldAllBe(n => n == 0);
        result.Detail.ShouldBeNull();
        result.Success.ShouldBeTrue();
        result.RunId.ShouldBe("migrations v0");
        // Said once for each time Nomad stops answering, not at every look.
        progress.Count(p => p.StartsWith("could not read the run's state, trying again")).ShouldBe(1);
        nomad.RunIds.Count.ShouldBe(1);
        nomad.Vars.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, "the job was stopped")]
    [InlineData(true, "could not be stopped and may still run")]
    public async Task ARun_WhoseStateStaysUnknown_FailsAtItsTimeout_AndSaysWhetherItWasStopped(bool stopFails, string expected)
    {
        using var nomad = new FakeNomad("complete");

        var (result, _) = await RunAsync(nomad, TimeSpan.Zero, Fault.Broken, (method, path) =>
            path == "/v1/job/migrations/allocations" || (stopFails && method == "DELETE" && path == "/v1/job/migrations"));

        result.Success.ShouldBeFalse();
        result.Detail.ShouldNotBeNull().ShouldContain("how it ended is unknown");
        result.Detail.ShouldContain(expected);
        nomad.Vars.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedRun_ThatPrintedOneLine_ShowsIt()
    {
        using var nomad = new FakeNomad("failed") { Output = "connection string is not set" };

        var (result, _) = await RunAsync(nomad, TimeSpan.FromSeconds(20), Fault.Broken, (_, _) => false);

        result.Success.ShouldBeFalse();
        result.Logs.ShouldNotBeNull().ShouldContain("connection string is not set");
    }

    [Fact]
    public async Task ARun_ThatCantBeRegistered_FailsAtOnce()
    {
        using var nomad = new FakeNomad("complete");

        var (result, _) = await RunAsync(nomad, TimeSpan.FromSeconds(20), Fault.TimedOut, (method, path) => method == "POST" && path == "/v1/jobs");

        result.Success.ShouldBeFalse();
        nomad.Requests.ShouldNotContain(r => r.Path == "/v1/job/migrations/allocations");
    }

    [Fact]
    public async Task Cancelling_StillEndsTheWait()
    {
        using var nomad = new FakeNomad("running");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(nomad, TimeSpan.FromSeconds(20), Fault.Broken, (_, path) =>
        {
            if (path == "/v1/job/migrations/allocations")
            {
                cancel.Cancel();
            }

            return false;
        }, cancel.Token));
    }

    /// <summary>One run with a secret, in which the requests that <paramref name="fails"/> picks fail.</summary>
    private static async Task<(JobRunResult Result, List<string> Progress)> RunAsync(
        FakeNomad nomad, TimeSpan timeout, Fault fault, Func<string, string, bool> fails, CancellationToken? ct = null)
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "migrations.nomad.json");
        await File.WriteAllTextAsync(path, JobFile, TestContext.Current.CancellationToken);
        using var client = new NomadClient(nomad.Address, null, NullLogger<NomadClient>.Instance, handler: new FaultyHandler(fault, fails));
        var progress = new List<string>();
        var request = new JobRunRequest
        {
            Manifest = new AspireManifest(), Config = new EnvironmentConfig(), OutputDirectory = dir.Path,
            Job = "migrations", OnProgress = progress.Add, Timeout = timeout
        };
        var result = await NomadJobRuns.RunAsync(client, path, "migrations", new Dictionary<string, string> { ["DB"] = "s3cret" },
            request, DateTimeOffset.UtcNow, (_, _) => Task.CompletedTask, ct ?? TestContext.Current.CancellationToken);
        return (result, progress);
    }

    private sealed class FaultyHandler(Fault fault, Func<string, string, bool> fails) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => !fails(request.Method.Method, request.RequestUri!.AbsolutePath) ? base.SendAsync(request, cancellationToken)
                : throw (fault == Fault.TimedOut
                    ? new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout", new TimeoutException())
                    : new HttpRequestException("Connection refused"));
    }

    private const string JobFile = """
        {"Job":{"ID":"migrations","Name":"migrations","Type":"service","Meta":{"deployify-managed":"true"},
          "TaskGroups":[{"Name":"migrations","Count":1,"Tasks":[{"Name":"migrations","Driver":"docker",
            "Templates":[{"EmbeddedTmpl":"{{ with nomadVar \"nomad/jobs/migrations\" -}}\nDB={{ (index . \"@@deployify-secrets-rev@@__DB\").Value | toJSON }}\n{{- end }}\n","DestPath":"secrets/deployify.env","Envvars":true}]}]}]}}
        """;

    /// <summary>Nomad's job, variable and allocation API for one batch job, <c>migrations</c>.</summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _outcome;
        private readonly object _gate = new();
        private long _version = -1;
        private string? _job;

        public FakeNomad(string outcome)
        {
            _outcome = outcome;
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
        public List<(string Method, string Path)> Requests { get; } = [];
        public Dictionary<string, string> Vars { get; } = [];
        public List<string> RunIds { get; } = [];

        /// <summary>What the run wrote, to either stream.</summary>
        public string? Output { get; init; }

        /// <summary>A job already registered under the name (its JSON), as if from before the run.</summary>
        public string? ExistingJob
        {
            set
            {
                _job = value;
                _version = 0;
            }
        }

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
                var body = await reader.ReadToEndAsync();
                var method = ctx.Request.HttpMethod;
                var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
                int status;
                string response;
                lock (_gate)
                {
                    Requests.Add((method, path));
                    try
                    {
                        (status, response) = Handle(method, path, body);
                    }
                    catch (Exception ex)
                    {
                        (status, response) = (500, ex.ToString());
                    }
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json";
                if (bytes.Length > 0) // an empty write ends the response twice, which garbles the next one
                {
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                }

                ctx.Response.Close();
            }
        }

        private (int, string) Handle(string method, string path, string body)
        {
            const string variable = "/v1/var/nomad/jobs/migrations";
            switch (method, path)
            {
                case ("GET", variable):
                    return Vars.Count == 0
                        ? (404, "variable not found")
                        : (200, JsonSerializer.Serialize(new { Path = "nomad/jobs/migrations", Items = Vars }));
                case ("PUT", variable):
                    Vars.Clear();
                    foreach (var item in JsonDocument.Parse(body).RootElement.EnumerateObject()
                                 .First(p => p.Name.Equals("Items", StringComparison.OrdinalIgnoreCase)).Value.EnumerateObject())
                    {
                        Vars[item.Name] = item.Value.GetString() ?? "";
                    }

                    return (200, body);
                case ("DELETE", variable):
                    Vars.Clear();
                    return (200, "");
                case ("GET", "/v1/job/migrations"):
                    if (_job is null)
                    {
                        return (404, "job not found");
                    }

                    var job = JsonNode.Parse(_job)!.AsObject();
                    job["Version"] = _version;
                    job["Status"] = "dead";
                    return (200, job.ToJsonString());
                case ("DELETE", "/v1/job/migrations"):
                    return (200, "{\"EvalID\":\"e2\"}");
                case ("GET", "/v1/client/fs/logs/alloc-0") when Output is not null:
                    return (200, Output);
                case ("POST", "/v1/jobs"):
                    var submitted = JsonNode.Parse(body)!["Job"]!.AsObject();
                    // Like Nomad: the same job again is no new version.
                    var spec = submitted.ToJsonString();
                    if (spec != _job)
                    {
                        _version++;
                        _job = spec;
                        RunIds.Add(submitted["Meta"]![NomadJobRuns.RunMetaKey]!.GetValue<string>());
                    }

                    return (200, "{\"EvalID\":\"e1\"}");
                case ("GET", "/v1/job/migrations/allocations"):
                    return (200, JsonSerializer.Serialize(Enumerable.Range(0, (int)_version + 1).Select(v => new
                    {
                        ID = $"alloc-{v}", JobVersion = v, CreateIndex = v, ClientStatus = _outcome
                    })));
                default:
                    return (404, "not found");
            }
        }

        public void Dispose() => _listener.Close();
    }
}
