using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>The registry password kept in a Nomad Variable that the task's secret block reads (registryAuth Secret).</summary>
public sealed class RegistryCredentialsTests
{
    private static JsonObject Job() => JsonNode.Parse("""
        {"ID":"api","Name":"api","Type":"service","TaskGroups":[{"Name":"api","Tasks":[{"Name":"api","Driver":"docker",
          "Config":{"image":"reg.io/api:1","auth":[{"username":"bob","password":"${secret.registry.password}"}]},
          "Secrets":[{"Name":"registry","Provider":"nomad","Path":"nomad/jobs/api/api"}]}]}]}
        """)!.AsObject();

    [Fact]
    public async Task Submitting_StoresThePassword_WhereTheSecretBlockReadsIt()
    {
        using var nomad = new FakeNomad("1.11.2");
        using var client = Client(nomad, "s3cr3t-pw");

        await client.SubmitJobAsync(Job(), TestContext.Current.CancellationToken);
        await client.SubmitJobAsync(Job(), TestContext.Current.CancellationToken);

        nomad.Vars["nomad/jobs/api/api"].ShouldBe(new Dictionary<string, string> { ["password"] = "s3cr3t-pw" });
        // Written once: the second submit finds it unchanged.
        nomad.Requests.Count(r => r == "PUT /v1/var/nomad/jobs/api/api").ShouldBe(1);
        nomad.Requests.ShouldContain("POST /v1/jobs");
        nomad.Bodies.Where(b => b.Contains("\"Job\"")).ShouldAllBe(b => !b.Contains("s3cr3t"));
    }

    [Theory]
    [InlineData(RegistryAuthMode.Secret)]
    [InlineData(RegistryAuthMode.JobSpec)]
    public async Task AGeneratedJob_LogsInToTheRegistry_WithThePassword_AndOnlyWhereTheModeSays(RegistryAuthMode mode)
    {
        using var dir = new TempDir();
        using var nomad = new FakeNomad("1.11.2");
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.TargetConfig["nomad"] = JsonSerializer.SerializeToElement(
            new NomadTargetConfig { RegistryUsername = "bob", RegistryPassword = "s3cr3t-pw", RegistryAuth = mode },
            TargetConfigJsonOptions.Default);
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        var job = (await generator.GenerateAsync(Fixtures.SingleService("api"), config, TestContext.Current.CancellationToken)).Single();
        var path = await generator.WriteJobAsync(job, config, dir.Path, TestContext.Current.CancellationToken);

        using var client = Client(nomad, "s3cr3t-pw");
        await client.SubmitJobAsync(path, null, TestContext.Current.CancellationToken);

        var sent = JsonNode.Parse(nomad.Bodies.Single(b => b.Contains("\"Job\"")))!["Job"]!["TaskGroups"]![0]!["Tasks"]![0]!;
        ((string?)sent["Config"]!["auth"]![0]!["username"]).ShouldBe("bob");
        if (mode == RegistryAuthMode.Secret)
        {
            // The task reads the password from the variable its secret block names; the job never carries it.
            var secretPath = (string)sent["Secrets"]![0]!["Path"]!;
            nomad.Vars[secretPath]["password"].ShouldBe("s3cr3t-pw");
            ((string?)sent["Config"]!["auth"]![0]!["password"]).ShouldBe("${secret.registry.password}");
        }
        else
        {
            // Swapped in on the way to Nomad, never written to disk or to a variable.
            ((string?)sent["Config"]!["auth"]![0]!["password"]).ShouldBe("s3cr3t-pw");
            (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldNotContain("s3cr3t");
            nomad.Vars.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task Planning_ChecksForTheSecretBlock_ButWritesNothing()
    {
        using var nomad = new FakeNomad("1.11.0");
        using var client = Client(nomad, "s3cr3t-pw");
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "api.nomad.json");
        await File.WriteAllTextAsync(path, new JsonObject { ["Job"] = Job() }.ToJsonString(), TestContext.Current.CancellationToken);

        (await client.PlanJobAsync(path, null, TestContext.Current.CancellationToken)).ShouldBe("Added");

        nomad.Requests.ShouldContain("POST /v1/jobs/parse");
        nomad.Requests.ShouldNotContain("GET /v1/agent/self"); // takes agent:read
        nomad.Requests.ShouldNotContain(r => r.StartsWith("PUT /v1/var", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANomadWithoutTheSecretBlock_IsRefused_BeforeTheJobIsSent()
    {
        // An older Nomad ignores fields it doesn't know: the job would run, and fail to pull.
        using var nomad = new FakeNomad("1.10.5");
        using var client = Client(nomad, "s3cr3t-pw");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.SubmitJobAsync(Job(), TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("Nomad 1.11 or later");
        ex.Message.ShouldContain("registryAuth");
        nomad.Requests.ShouldNotContain("POST /v1/jobs");
        nomad.Vars.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("pa#ss")]
    [InlineData("pa\"ss")]
    [InlineData("pa'ss")]
    [InlineData(" pass")]
    [InlineData("pass ")]
    [InlineData("pa\nss")]
    public async Task APasswordTheSecretBlockWouldChange_IsRefused(string password)
    {
        using var nomad = new FakeNomad("1.11.0");
        using var client = Client(nomad, password);

        (await Should.ThrowAsync<InvalidOperationException>(() => client.SubmitJobAsync(Job(), TestContext.Current.CancellationToken)))
            .Message.ShouldContain("registryAuth");
        nomad.Vars.ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobWithoutTheSecretBlock_DoesntCheckForIt()
    {
        using var nomad = new FakeNomad("1.5.0");
        using var client = Client(nomad, null);
        var job = Job();
        job["TaskGroups"]![0]!["Tasks"]![0]!.AsObject().Remove("Secrets");

        await client.SubmitJobAsync(job, TestContext.Current.CancellationToken);

        nomad.Requests.ShouldNotContain("POST /v1/jobs/parse");
    }

    [Theory]
    [InlineData("{\"team\":\"billing\"}", false)]
    [InlineData(null, false)]
    [InlineData("{\"deployify-managed\":\"true\"}", true)]
    [InlineData("{\"deployify-job\":\"api\",\"deployify-run\":\"r\"}", true)]
    public async Task Submitting_OverAJobDeployifyDidntCreate_IsRefused(string? meta, bool allowed)
    {
        using var nomad = new FakeNomad("1.11.0") { ExistingJob = meta is null ? "{\"ID\":\"api\"}" : $"{{\"ID\":\"api\",\"Meta\":{meta}}}" };
        using var client = Client(nomad, null);
        var job = Job();
        job["TaskGroups"]![0]!["Tasks"]![0]!.AsObject().Remove("Secrets");

        if (allowed)
        {
            await client.SubmitJobAsync(job, TestContext.Current.CancellationToken);
            nomad.Requests.ShouldContain("POST /v1/jobs");
        }
        else
        {
            (await Should.ThrowAsync<InvalidOperationException>(() => client.SubmitJobAsync(job, TestContext.Current.CancellationToken)))
                .Message.ShouldContain("Deployify didn't create");
            nomad.Requests.ShouldNotContain("POST /v1/jobs");
        }
    }

    private static NomadClient Client(FakeNomad nomad, string? password)
        => new(nomad.Address, null, NullLogger<NomadClient>.Instance, registryPassword: password);

    private sealed class FakeNomad : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _version;

        public FakeNomad(string version)
        {
            _version = version;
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
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public Dictionary<string, Dictionary<string, string>> Vars { get; } = [];
        public string? ExistingJob { get; set; }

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
                var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath);
                int status;
                string response;
                lock (Requests)
                {
                    Requests.Add($"{ctx.Request.HttpMethod} {path}");
                    Bodies.Add(body);
                    try
                    {
                        (status, response) = Handle(ctx.Request.HttpMethod, path, body);
                    }
                    catch (Exception ex)
                    {
                        (status, response) = (500, ex.ToString());
                    }
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = status;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        private (int, string) Handle(string method, string path, string body)
        {
            if (path.StartsWith("/v1/var/", StringComparison.Ordinal))
            {
                var name = path["/v1/var/".Length..];
                if (method == "PUT")
                {
                    Vars[name] = JsonDocument.Parse(body).RootElement.EnumerateObject()
                        .First(p => p.Name.Equals("Items", StringComparison.OrdinalIgnoreCase)).Value.EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "");
                    return (200, body);
                }

                return Vars.TryGetValue(name, out var items)
                    ? (200, JsonSerializer.Serialize(new { Path = name, Items = items }))
                    : (404, "variable not found");
            }

            return (method, path) switch
            {
                ("GET", "/v1/agent/self") => (403, "Permission denied"), // like for a token without agent:read
                ("POST", "/v1/jobs/parse") => Version.Parse(_version) >= new Version(1, 11)
                    ? (200, "{\"ID\":\"check\"}")
                    : (400, "Failed to parse job: input.hcl:5,7-13: Unsupported block type; Blocks of type \"secret\" are not expected here."),
                ("GET", "/v1/job/api") => ExistingJob is null ? (404, "job not found") : (200, ExistingJob),
                ("POST", "/v1/jobs") => (200, "{\"EvalID\":\"e1\"}"),
                ("POST", "/v1/job/api/plan") => (200, "{\"Diff\":{\"Type\":\"Added\"}}"),
                _ => (404, "not found")
            };
        }

        public void Dispose() => _listener.Close();
    }
}
