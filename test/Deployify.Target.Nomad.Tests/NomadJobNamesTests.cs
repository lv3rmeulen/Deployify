using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ResourceSources;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// The <c>jobPrefix</c> setting: every name that several environments would share in a Nomad namespace
/// carries it, and a job belongs only to the environment with exactly its prefix.
/// </summary>
public sealed class NomadJobNamesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void WithoutAPrefix_AJobIsNamedAfterItsService_AndItsMetaIsUnchanged()
    {
        var names = new NomadJobNames(" ");

        names.JobId("api").ShouldBe("api");
        names.Service("pr-42-api").ShouldBe("pr-42-api");
        names.Volume("data").ShouldBe("data");
        // Anything more would change, and so redeploy, every job of an environment that has no prefix.
        names.Meta().ShouldBe(new Dictionary<string, string> { [NomadClient.ManagedMetaKey] = "true" });
    }

    [Fact]
    public void WithAPrefix_NamesGoBothWays()
    {
        var names = new NomadJobNames("pr-42");

        names.JobId("api").ShouldBe("pr-42-api");
        names.Service("pr-42-api").ShouldBe("api");
        names.Volume("app.host-pg-data").ShouldBe("pr-42-app.host-pg-data");
        names.Meta()[NomadJobNames.PrefixMetaKey].ShouldBe("pr-42");
    }

    [Theory]
    [InlineData("PR_42")]
    [InlineData("pr-42-")]
    [InlineData("pr 42")]
    public void APrefixThatCantStartAName_IsRefused(string prefix)
        => Should.Throw<FormatException>(() => new NomadJobNames(prefix)).Message.ShouldContain("such as 'pr-42'");

    [Fact]
    public void ANameLongerThanNomadTakes_IsRefused_OnlyWithAPrefix()
    {
        var service = new string('a', 60);

        new NomadJobNames("pr").JobId(service).Length.ShouldBe(63);
        Should.Throw<InvalidOperationException>(() => new NomadJobNames("pr-1").JobId(service)).Message.ShouldContain("shorter jobPrefix");
        new NomadJobNames(null).JobId(new string('a', 70)).Length.ShouldBe(70);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("pr-1", "pr-1", true)]
    [InlineData(null, "pr-1", false)] // the base doesn't own a PR environment's job
    [InlineData("pr-1", null, false)]
    [InlineData("pr", "pr-1", false)] // exact, not "starts with"
    public void AJob_BelongsToTheEnvironmentWithExactlyItsPrefix(string? environment, string? job, bool own)
    {
        var meta = new NomadJobNames(job).Meta();
        var names = new NomadJobNames(environment);

        names.HasPrefix(meta).ShouldBe(own);
        var reason = names.ForeignReason("x", meta);
        if (own)
        {
            reason.ShouldBeNull();
        }
        else
        {
            reason.ShouldNotBeNull().ShouldContain("another Deployify environment");
        }
    }

    [Fact]
    public void ARunOnceJob_BelongsToItsEnvironment_AndAnUnmarkedJobToNobody()
    {
        var run = new Dictionary<string, string> { [NomadJobRuns.JobMetaKey] = "pr-1-migrate", [NomadJobNames.PrefixMetaKey] = "pr-1" };

        new NomadJobNames("pr-1").ForeignReason("pr-1-migrate", run).ShouldBeNull();
        new NomadJobNames(null).ForeignReason("pr-1-migrate", run).ShouldNotBeNull();
        new NomadJobNames(null).ForeignReason("api", null).ShouldNotBeNull().ShouldContain("Deployify didn't create");
    }

    [Fact]
    public async Task EveryNameAJobShares_CarriesThePrefix()
    {
        var manifest = JsonSerializer.Deserialize<AspireManifest>("""
            {
              "resources": {
                "password": { "type": "parameter.v0", "value": "{password.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } },
                "pg": {
                  "type": "container.v0", "image": "reg.example.com/pg:16", "env": { "POSTGRES_PASSWORD": "{password.value}" },
                  "volumes": [{ "name": "pg-data", "target": "/data" }],
                  "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "targetPort": 5432 } }
                },
                "api": { "type": "container.v0", "image": "api:1", "env": { "PG": "{pg.bindings.tcp.host}:{pg.bindings.tcp.port}" } }
              }
            }
            """)!;
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(), "nomad",
            new { jobPrefix = "pr-42", registryUsername = "u", registryPassword = "p", registryServer = "https://reg.example.com" });
        config.Parameters["password"] = "secret";
        using var dir = new TempDir();
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);

        var jobs = await generator.GenerateAsync(manifest, config, Ct);
        jobs.Select(j => (j.Name, j.JobId)).ShouldBe([("pg", "pr-42-pg"), ("api", "pr-42-api")]);
        var pgPath = await generator.WriteJobAsync(jobs[0], config, dir.Path, Ct);
        Path.GetFileName(pgPath).ShouldBe("pr-42-pg.nomad.json");
        var pg = await ReadAsync(pgPath);
        var api = await ReadAsync(await generator.WriteJobAsync(jobs[1], config, dir.Path, Ct));

        ((string)pg["ID"]!).ShouldBe("pr-42-pg");
        ((string)pg["Meta"]![NomadJobNames.PrefixMetaKey]!).ShouldBe("pr-42");
        var group = pg["TaskGroups"]![0]!;
        ((string)group["Services"]![0]!["Name"]!).ShouldBe("pr-42-pg");
        ((string)group["Volumes"]!.AsObject().Single().Value!["Source"]!).ShouldBe("pr-42-pg-data");
        var task = group["Tasks"]![0]!;
        ((string)task["Templates"]![0]!["EmbeddedTmpl"]!).ShouldContain("nomadVar \"nomad/jobs/pr-42-pg\"");
        // The task's identity may read nomad/jobs/{job}/{group}.
        ((string)task["Secrets"]![0]!["Path"]!).ShouldBe($"nomad/jobs/pr-42-pg/{(string)group["Name"]!}");

        // A caller looks up its own environment's service, not the base's.
        var lookup = (string)api["TaskGroups"]![0]!["Tasks"]![0]!["Templates"]![0]!["EmbeddedTmpl"]!;
        lookup.ShouldContain("nomadService 1 (env \"NOMAD_ALLOC_ID\") \"pr-42-pg\"");
    }

    [Fact]
    public async Task ATarget_WorksOnThePrefixedJob_AndSpeaksOfTheService()
    {
        using var nomad = new FakeNomad();
        var target = Target();
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(), "nomad", new { address = nomad.Address, jobPrefix = "pr-42" });

        (await target.ListManagedAsync(config, Ct)).Select(m => m.Name).ShouldBe(["api"]);

        var snapshot = await target.CaptureAsync(new AspireManifest(), config, "api", Ct);
        snapshot.ServiceName.ShouldBe("api");
        snapshot.Existed.ShouldBeTrue();
        (await target.ObserveAsync(config, "api", "3", Ct)).State.ShouldBe(HealthState.Healthy);
        await target.RestoreAsync(config, new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "2" }, Ct);

        // Its own task's log, not the Connect proxy's.
        var logs = await target.ReadLogsAsync(config, new ServiceLogQuery { Service = "api" }, Ct).ToListAsync(Ct);
        logs.ShouldNotBeEmpty();
        nomad.LogTasks.Distinct().ShouldBe(["api"]);

        await target.DeleteServiceAsync(config, "api", new DeleteOptions(), Ct);

        nomad.Requests.ShouldContain("POST /v1/job/pr-42-api/revert");
        nomad.Requests.ShouldContain("DELETE /v1/job/pr-42-api");
        nomad.Requests.Where(r => r.Contains("/v1/job/") || r.Contains("/v1/var/")).ShouldAllBe(r => r.Contains("pr-42-api"));
    }

    [Theory]
    [InlineData(null, "api", "api")]
    [InlineData("pr-42", "api", "pr-42-api")]
    public async Task TheDashboard_ShowsOnlyTheEnvironmentsJobs_UnderTheirServiceNames(string? prefix, string resource, string job)
    {
        using var nomad = new FakeNomad();
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(), "nomad", new { address = nomad.Address, jobPrefix = prefix });
        await using var source = Target().CreateResourceSource(config, new ResourceSourceOptions(), NullLoggerFactory.Instance);

        var resources = await source.WatchAsync(Ct).FirstAsync(Ct);

        var shown = resources.Single(r => r.ResourceType == "NomadJob");
        shown.Name.ShouldBe(resource);
        shown.Properties.Single(p => p.Name == "nomad.job").Value.ShouldBe(job);
    }

    private static NomadDeploymentTarget Target()
        => new(new JobGenerator(NullLogger<JobGenerator>.Instance), Substitute.For<IPublisher>(),
            NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);

    private static async Task<JsonNode> ReadAsync(string path) => JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!["Job"]!;

    /// <summary>A namespace with the base's api and pr-42's.</summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();

        public List<string> Requests { get; } = [];

        public List<string> LogTasks { get; } = [];

        public string Address { get; }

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

                var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
                Requests.Add($"{ctx.Request.HttpMethod} {path}");
                if (ctx.Request.QueryString["task"] is { } task)
                {
                    LogTasks.Add(task);
                }

                const string meta = "\"Meta\": { \"deployify-managed\": \"true\", \"deployify-job-prefix\": \"pr-42\" }";
                var body = path switch
                {
                    "/v1/jobs" => $$"""[{ "ID": "api", "Status": "running", "Meta": { "deployify-managed": "true" } }, { "ID": "pr-42-api", "Status": "running", {{meta}} }]""",
                    "/v1/vars" or "/v1/allocations" => "[]",
                    _ when path.EndsWith("/deployments", StringComparison.Ordinal) =>
                        """[{ "ID": "d", "JobVersion": 3, "Status": "successful", "TaskGroups": { "api": { "DesiredTotal": 1, "HealthyAllocs": 1 } } }]""",
                    _ when path.EndsWith("/allocations", StringComparison.Ordinal) =>
                        """[{ "ID": "a1", "ClientStatus": "running", "TaskStates": { "connect-proxy-pr-42-api": {}, "api": {} } }]""",
                    _ when path.StartsWith("/v1/client/fs/logs/", StringComparison.Ordinal) => "hello\n",
                    _ when path.StartsWith("/v1/job/", StringComparison.Ordinal) => $$"""{ "ID": "pr-42-api", "Version": 3, "Status": "running", {{meta}} }""",
                    _ => null
                };
                ctx.Response.StatusCode = body is null ? 404 : 200;
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body ?? "not found"));
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
