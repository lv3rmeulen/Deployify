using System;
using System.Collections.Generic;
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
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// A service's volumes become Nomad host volumes that its job mounts, so its data stays on the node
/// that has it instead of being lost when the allocation moves.
/// </summary>
public sealed class NomadVolumeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Func<TimeSpan, CancellationToken, Task> NoWait = (_, _) => Task.CompletedTask;

    private static readonly RolloutStrategy Canary = new(RolloutStrategyKind.Canary, [], TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

    private const string ManifestJson = """
        {
          "resources": {
            "pg": {
              "type": "container.v0",
              "image": "docker.io/library/postgres:17.6",
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } },
              "volumes": [
                { "name": "app.apphost-0a1b2c3d4e-pg-data", "target": "/var/lib/postgresql/data", "readOnly": false },
                { "target": "/scratch", "readOnly": false },
                { "name": "seed", "target": "/seed", "readOnly": true }
              ],
              "bindMounts": [ { "source": "C:\\dev\\init", "target": "/docker-entrypoint-initdb.d", "readOnly": true } ]
            },
            "api": {
              "type": "container.v0",
              "image": "api:1",
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 } }
            }
          }
        }
        """;

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>(ManifestJson)!;

    private readonly FakeNomad _nomad = new();

    private NomadClient Client() => new(_nomad.Address, null, NullLogger<NomadClient>.Instance, "apps");

    // ── Job files ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Volumes_AreHostVolumesOfTheGroup_MountedIntoTheTask()
    {
        var pg = await JobAsync("pg");

        var volumes = pg.Group["Volumes"]!.AsObject();
        volumes.Select(v => v.Key).ShouldBe(["app_apphost-0a1b2c3d4e-pg-data", "pg-volume-2", "seed"]);
        var data = volumes["app_apphost-0a1b2c3d4e-pg-data"]!;
        ((string?)data["Type"]).ShouldBe("host");
        ((string?)data["Source"]).ShouldBe("app.apphost-0a1b2c3d4e-pg-data");
        data.AsObject().ContainsKey("ReadOnly").ShouldBeFalse();
        ((bool?)volumes["seed"]!["ReadOnly"]).ShouldBe(true);

        var mounts = pg.Task()["VolumeMounts"]!.AsArray();
        mounts.Select(m => ((string)m!["Volume"]!, (string)m["Destination"]!)).ShouldBe(
        [
            ("app_apphost-0a1b2c3d4e-pg-data", "/var/lib/postgresql/data"),
            ("pg-volume-2", "/scratch"),
            ("seed", "/seed")
        ]);
    }

    [Fact]
    public async Task BindMounts_AreLeftOut()
        => (await JobAsync("pg")).Task()["VolumeMounts"]!.AsArray()
            .ShouldNotContain(m => (string)m!["Destination"]! == "/docker-entrypoint-initdb.d");

    [Fact]
    public async Task AServiceWithoutVolumes_HasNoVolumeBlocks()
    {
        var api = await JobAsync("api");

        api.Group.ContainsKey("Volumes").ShouldBeFalse();
        api.Task().ContainsKey("VolumeMounts").ShouldBeFalse();
    }

    [Fact]
    public async Task RawExec_MountsNoVolumes()
    {
        var pg = await JobAsync("pg", Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec));

        pg.Group.ContainsKey("Volumes").ShouldBeFalse();
        pg.Task().ContainsKey("VolumeMounts").ShouldBeFalse();
    }

    [Fact]
    public async Task CanaryAndBlueGreen_AreRefused_ForAServiceWithAWritableVolume()
    {
        var target = new NomadDeploymentTarget(new JobGenerator(NullLogger<JobGenerator>.Instance),
            Substitute.For<IPublisher>(), NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);

        (await target.GetStrategyUnsupportedReasonAsync(Manifest(), Fixtures.NomadConfig(), "pg", Canary, Ct))
            .ShouldNotBeNull().ShouldContain("app.apphost-0a1b2c3d4e-pg-data");
        (await target.GetStrategyUnsupportedReasonAsync(Manifest(), Fixtures.NomadConfig(), "api", Canary, Ct))
            .ShouldBeNull();
    }

    [Fact]
    public void OnlyReadOnlyVolumes_DontStopACanary()
        => NomadVolumes.StrategyUnsupportedReason([new NomadVolume("seed", "seed", "/seed", ReadOnly: true)]).ShouldBeNull();

    // ── Creating host volumes ─────────────────────────────────────────────────

    [Fact]
    public async Task Apply_CreatesMissingHostVolumes_InTheNamespaceAndDatacenters_AndWaitsUntilReady()
    {
        _nomad.Existing["seed"] = "ready";
        _nomad.PendingChecks = 2;
        using var client = Client();

        await NomadVolumes.EnsureAsync(client, await VolumesAsync("pg"), ["dc1", "dc2"], NullLogger.Instance, Ct, NoWait);

        _nomad.Created.Select(c => (string)c["Name"]!).ShouldBe(["app.apphost-0a1b2c3d4e-pg-data", "pg-volume-2"]);
        var created = _nomad.Created[0];
        ((string?)created["Namespace"]).ShouldBe("apps");
        // Nomad's built-in plugin, which makes a directory in the client's host_volumes_dir.
        ((string?)created["PluginID"]).ShouldBe("mkdir");
        // Nomad's scheduler wants the one for a group that writes to it, the other for a read-only one.
        created["RequestedCapabilities"]!.AsArray().Select(c => ((string)c!["AccessMode"]!, (string)c["AttachmentMode"]!))
            .ShouldBe([("single-node-writer", "file-system"), ("single-node-reader-only", "file-system")]);
        var constraint = created["Constraints"]!.AsArray().Single()!;
        ((string?)constraint["LTarget"]).ShouldBe("${node.datacenter}");
        ((string?)constraint["RTarget"]).ShouldBe("dc1,dc2");
        ((string?)constraint["Operand"]).ShouldBe("set_contains_any");
        _nomad.Requests.ShouldContain(r => r.Method == "PUT" && r.Path == "/v1/volume/host/create" && r.Query.Contains("namespace=apps"));
        _nomad.Existing.Values.ShouldAllBe(s => s == "ready");
    }

    [Fact]
    public async Task Apply_LeavesExistingHostVolumesAlone()
    {
        _nomad.Existing["app.apphost-0a1b2c3d4e-pg-data"] = "ready";
        _nomad.Existing["pg-volume-2"] = "ready";
        _nomad.Existing["seed"] = "ready";
        using var client = Client();

        await NomadVolumes.EnsureAsync(client, await VolumesAsync("pg"), ["dc1"], NullLogger.Instance, Ct, NoWait);

        _nomad.Created.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWildcardDatacenter_PutsNoConstraintOnTheVolume()
    {
        using var client = Client();

        await NomadVolumes.EnsureAsync(client, [new NomadVolume("d", "d", "/d", false)], ["*"], NullLogger.Instance, Ct, NoWait);

        _nomad.Created.Single().ContainsKey("Constraints").ShouldBeFalse();
    }

    [Fact]
    public async Task ANomadThatCantCreateHostVolumes_SaysWhatToDoInstead()
    {
        _nomad.CreateFails = true;
        using var client = Client();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            NomadVolumes.EnsureAsync(client, [new NomadVolume("d", "d", "/d", false)], ["dc1"], NullLogger.Instance, Ct, NoWait));

        ex.Message.ShouldContain("Nomad 1.10");
        ex.Message.ShouldContain("createVolumes");
    }

    // ── Read-only volumes ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("single-node-multi-writer", true, "single-node-multi-writer")]
    [InlineData("single-node-single-writer", true, "single-node-single-writer")]
    [InlineData("single-node-writer", false)] // one an earlier Deployify created: Nomad places no reader of it
    [InlineData("single-node-writer single-node-reader-only", true)]
    [InlineData("single-node-reader-only", true)]
    [InlineData("", true)] // not a dynamic volume: one from the clients' configuration
    public async Task AReadOnlyVolume_IsAskedForInAWayNomadCanPlace_AndStaysReadOnlyInTheTask(
        string accessModes, bool readOnly, string? asked = null)
    {
        _nomad.Existing["app.apphost-0a1b2c3d4e-pg-data"] = "ready";
        if (accessModes.Length > 0)
        {
            _nomad.Existing["seed"] = "ready";
            _nomad.AccessModes["seed"] = accessModes.Split(' ');
        }

        using var dir = new TempDir();
        using var client = Client();
        var path = await WriteJobAsync("pg", dir.Path);

        await client.PlanJobAsync(path, null, Ct);
        await client.SubmitJobAsync(path, null, Ct);

        // Plan and apply send the same, so a deployed job shows no change.
        _nomad.Submitted.Count.ShouldBeGreaterThanOrEqualTo(2);
        foreach (var job in _nomad.Submitted)
        {
            var group = job["TaskGroups"]![0]!;
            ((bool)group["Volumes"]!["seed"]!["ReadOnly"]!).ShouldBe(readOnly);
            ((string?)group["Volumes"]!["seed"]!["AccessMode"]).ShouldBe(asked);
            var mounts = group["Tasks"]![0]!["VolumeMounts"]!.AsArray();
            ((bool)mounts.Single(m => (string?)m!["Volume"] == "seed")!["ReadOnly"]!).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ATokenThatCantListHostVolumes_StillSubmitsTheJob()
    {
        _nomad.ListFails = true;
        using var dir = new TempDir();
        using var client = Client();

        await client.SubmitJobAsync(await WriteJobAsync("pg", dir.Path), null, Ct);

        ((bool)_nomad.Submitted[^1]["TaskGroups"]![0]!["Volumes"]!["seed"]!["ReadOnly"]!).ShouldBeTrue();
    }

    [Theory]
    [InlineData("single-node-writer single-node-reader-only", null)] // one Deployify created
    [InlineData("single-node-single-writer single-node-writer", null)]
    [InlineData("single-node-multi-writer", "single-node-multi-writer")]
    [InlineData("single-node-single-writer", "single-node-single-writer")]
    public async Task AWritableVolume_IsAskedForInAModeItAllows(string accessModes, string? asked)
    {
        const string Name = "app.apphost-0a1b2c3d4e-pg-data";
        _nomad.Existing[Name] = "ready";
        _nomad.AccessModes[Name] = accessModes.Split(' ');
        using var dir = new TempDir();
        using var client = Client();

        await client.SubmitJobAsync(await WriteJobAsync("pg", dir.Path), null, Ct);

        var request = _nomad.Submitted[^1]["TaskGroups"]![0]!["Volumes"]!.AsObject().Single(v => (string?)v.Value!["Source"] == Name).Value!;
        ((string?)request["AccessMode"]).ShouldBe(asked);
        ((bool?)request["ReadOnly"] ?? false).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{"missing compatible host volumes":1}""", 0, true)]
    [InlineData("""{"missing compatible host volumes":1}""", 1, false)] // the volume's node is full
    [InlineData("""{"missing drivers":1}""", 0, false)]
    public async Task AJobItsVolumesKeepFromBeingPlaced_IsWarnedAbout_AndStillSubmitted(string filtered, int exhausted, bool warns)
    {
        // Nomad leaves volumes that a token can't read out of the list, without an error.
        _nomad.PlanResponse = $$"""{ "FailedTGAllocs": { "pg": { "ConstraintFiltered": {{filtered}}, "NodesExhausted": {{exhausted}} } } }""";
        var log = Substitute.For<ILogger<NomadClient>>();
        using var dir = new TempDir();
        using var client = new NomadClient(_nomad.Address, null, log);
        var path = await WriteJobAsync("pg", dir.Path);

        await client.PlanJobAsync(path, null, Ct); // apply may still create the volumes: no warning yet
        Warnings(log).ShouldBeEmpty();
        await client.SubmitJobAsync(path, null, Ct);

        Warnings(log).Count.ShouldBe(warns ? 1 : 0);
        Warnings(log).ShouldAllBe(w => w.Contains("app.apphost-0a1b2c3d4e-pg-data") && w.Contains("host-volume-read"));
        _nomad.Requests.ShouldContain(r => r.Method == "POST" && r.Path == "/v1/jobs");
    }

    private static List<string> Warnings(ILogger log)
        => [.. log.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "Log" && (LogLevel)c.GetArguments()[0]! == LogLevel.Warning)
            .Select(c => c.GetArguments()[2]!.ToString()!)];

    // ── Destroy ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Destroy_KeepsTheJobsHostVolumes()
    {
        _nomad.JobJson = JobWithVolume("pgdata");
        _nomad.Existing["pgdata"] = "ready";
        using var client = Client();

        await NomadLifecycle.DeleteServiceAsync(client, "pg", new DeleteOptions { KeepSecrets = true }, NullLogger.Instance, Ct, NoWait);

        _nomad.Existing.ShouldContainKey("pgdata");
        NomadLifecycle.DescribeKept("apps", new DeleteOptions()).ShouldContain(k => k.Contains("host volumes"));
    }

    [Fact]
    public async Task DestroyWithVolumes_DeletesThem_OnceTheStoppedJobLetsGo()
    {
        _nomad.JobJson = JobWithVolume("pgdata");
        _nomad.Existing["pgdata"] = "ready";
        _nomad.Existing["other"] = "ready";
        _nomad.InUseDeletes = 2;
        using var client = Client();

        await NomadLifecycle.DeleteServiceAsync(client, "pg", new DeleteOptions { KeepSecrets = true, RemoveVolumes = true },
            NullLogger.Instance, Ct, NoWait);

        _nomad.Existing.Keys.ShouldBe(["other"]);
        NomadLifecycle.DescribeKept("apps", new DeleteOptions { RemoveVolumes = true }).ShouldNotContain(k => k.Contains("host volumes"));
    }

    [Fact]
    public void Sources_ReadsTheHostVolumesOfAJob()
        => NomadVolumes.Sources(JobWithVolume("pgdata")).ShouldBe(["pgdata"]);

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static async Task<NomadJobJson> JobAsync(string service, EnvironmentConfig? config = null)
    {
        config ??= Fixtures.NomadConfig();
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        var job = (await generator.GenerateAsync(Manifest(), config, Ct)).Single(j => j.Name == service);
        using var dir = new TempDir();
        return await NomadJobJson.ReadAsync(await generator.WriteJobAsync(job, config, dir.Path, Ct));
    }

    private static async Task<string> WriteJobAsync(string service, string directory)
    {
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        var job = (await generator.GenerateAsync(Manifest(), Fixtures.NomadConfig(), Ct)).Single(j => j.Name == service);
        return await generator.WriteJobAsync(job, Fixtures.NomadConfig(), directory, Ct);
    }

    private static async Task<IReadOnlyList<NomadVolume>> VolumesAsync(string service)
        => (await new JobGenerator(NullLogger<JobGenerator>.Instance).GenerateAsync(Manifest(), Fixtures.NomadConfig(), Ct))
            .Single(j => j.Name == service).Volumes;

    private static string JobWithVolume(string source)
        => """{"ID":"pg","TaskGroups":[{"Name":"pg","Volumes":{"data":{"Name":"data","Type":"host","Source":""" + JsonSerializer.Serialize(source) + "}}}]}";

    public void Dispose() => _nomad.Dispose();

    /// <summary>The slice of the Nomad API that host volumes and destroy use.</summary>
    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();

        /// <summary>Host volumes by name, with their state.</summary>
        public Dictionary<string, string> Existing { get; } = new(StringComparer.Ordinal);

        public List<JsonObject> Created { get; } = [];
        public List<(string Method, string Path, string Query)> Requests { get; } = [];

        /// <summary>Times a new volume still reads as pending before it is ready.</summary>
        public int PendingChecks { get; set; }

        /// <summary>Times a delete fails because an allocation still holds the volume.</summary>
        public int InUseDeletes { get; set; }

        public bool CreateFails { get; set; }

        public bool ListFails { get; set; }

        public string PlanResponse { get; set; } = "{}";

        /// <summary>The access modes of existing volumes; a volume that isn't here has the writer's.</summary>
        public Dictionary<string, string[]> AccessModes { get; } = [];

        /// <summary>The jobs sent to be planned and registered.</summary>
        public List<JsonObject> Submitted { get; } = [];

        /// <summary>GET /v1/job/pg; null when there's no job.</summary>
        public string? JobJson { get; set; }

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

                using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                int status;
                string response;
                lock (this)
                {
                    var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
                    Requests.Add((ctx.Request.HttpMethod, path, ctx.Request.Url.Query));
                    (status, response) = Handle(ctx.Request.HttpMethod, path, body);
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        private (int, string) Handle(string method, string path, string body)
        {
            switch (method, path)
            {
                case ("POST", "/v1/job/pg/plan"):
                case ("POST", "/v1/jobs"):
                    Submitted.Add(JsonNode.Parse(body)!["Job"]!.DeepClone().AsObject());
                    return (200, path.EndsWith("/plan") ? PlanResponse : "{}");
                case ("GET", "/v1/volumes") when ListFails:
                    return (403, "Permission denied");
                case ("GET", "/v1/volumes"):
                    return (200, JsonSerializer.Serialize(Existing.Select(v => new { ID = Id(v.Key), Name = v.Key, State = v.Value })));
                case ("PUT", "/v1/volume/host/create"):
                    if (CreateFails)
                    {
                        return (404, "Invalid URL");
                    }

                    var volume = JsonNode.Parse(body)!["Volume"]!.AsObject();
                    // Nomad requires both to create a volume.
                    if (volume["PluginID"] is null || volume["RequestedCapabilities"] is not JsonArray { Count: > 0 })
                    {
                        return (400, "volume must have a plugin ID and at least one capability");
                    }

                    Created.Add(volume);
                    var name = (string)volume["Name"]!;
                    Existing[name] = "pending";
                    return (200, JsonSerializer.Serialize(new { Volume = new { ID = Id(name), Name = name, State = "pending" } }));
                case ("GET", "/v1/job/pg"):
                    return JobJson is null ? (404, "job not found") : (200, JobJson);
                case ("DELETE", "/v1/job/pg"):
                    JobJson = null;
                    return (200, "{\"EvalID\":\"e\"}");
            }

            if (path.StartsWith("/v1/volume/host/", StringComparison.Ordinal))
            {
                var name = Existing.Keys.FirstOrDefault(n => Id(n) == path["/v1/volume/host/".Length..]);
                if (name is null)
                {
                    return (404, "volume not found");
                }

                if (method == "DELETE")
                {
                    if (InUseDeletes-- > 0)
                    {
                        return (400, "volume is in use");
                    }

                    Existing.Remove(name);
                    return (200, "{}");
                }

                if (Existing[name] == "pending" && PendingChecks-- <= 0)
                {
                    Existing[name] = "ready";
                }

                return (200, JsonSerializer.Serialize(new
                {
                    ID = Id(name), Name = name, State = Existing[name],
                    RequestedCapabilities = (AccessModes.GetValueOrDefault(name) ?? ["single-node-writer"])
                        .Select(m => new { AccessMode = m, AttachmentMode = "file-system" })
                }));
            }

            return (404, "not found");
        }

        private static string Id(string name) => "id-" + name.Replace('.', '-');

        public void Dispose() => _listener.Close();
    }
}
