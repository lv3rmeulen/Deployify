using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Compose.Tests;

/// <summary><c>deployify generate --portable</c>: compose files that run without Deployify (#155).</summary>
public sealed class ComposePortableTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Manifest = """
        { "resources": {
          "pw": { "type": "parameter.v0", "value": "{pw.inputs.value}", "inputs": { "value": { "type": "string", "secret": true } } },
          "pw-uri": { "type": "annotated.string", "value": "{pw.value}", "filter": "uri" },
          "user": { "type": "parameter.v0", "value": "{user.inputs.value}", "inputs": { "value": { "type": "string" } } },
          "db": { "type": "container.v0", "image": "postgres:17", "env": { "PW": "{pw.value}" }, "volumes": [ { "name": "data", "target": "/data" } ] },
          "migrate": { "type": "container.v0", "image": "migrate:1", "env": { "DB": "{db.bindings.tcp.host}" } },
          "web": { "type": "project.v0", "path": "web.csproj",
            "args": [ "{pw.value}" ],
            "env": { "CONN": "User={user.value};Password={pw.value}", "URI": "x://{pw-uri.value}@db", "TEXT": "$5 ${Parameters__pw}" },
            "bindMounts": [ { "source": "/src/realms", "target": "/realms", "readOnly": true } ] }
        } }
        """;

    private readonly TempDir _dir = new();
    private readonly EnvironmentConfig _config = Fixtures.ComposeConfig();

    public void Dispose() => _dir.Dispose();

    private async Task<(YamlMappingNode Root, string Compose, string? Example)> WriteAsync(string json = Manifest)
    {
        _config.Parameters.TryAdd("pw", "S3cret");
        _config.Parameters.TryAdd("user", "bob");
        _config.ParameterSource = new WithheldSecretsParameterSource(ParameterResolution.For(_config));
        var source = JsonSerializer.Deserialize<AspireManifest>(json)!;
        source.Resources["db"].Bindings ??= new() { ["tcp"] = new() { Scheme = "tcp", Protocol = "tcp", TargetPort = 5432 } };
        var manifest = source.WithDashboardIfEnabled(_config).WithInferredReferences().WithJobs(_config);
        var target = new ComposeDeploymentTarget(Substitute.For<Core.Interfaces.IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance);

        await target.GeneratePortableAsync(manifest, JobPlan.Build(manifest, _config), _config, _dir.Path, Ct);

        var compose = await File.ReadAllTextAsync(Path.Combine(_dir.Path, "compose.yml"), Ct);
        var example = Path.Combine(_dir.Path, ".env.example");
        var stream = new YamlStream();
        stream.Load(new StringReader(compose));
        return ((YamlMappingNode)stream.Documents[0].RootNode, compose, File.Exists(example) ? await File.ReadAllTextAsync(example, Ct) : null);
    }

    private static YamlNode At(YamlNode node, params string[] path) => path.Aggregate(node, (n, key) => n[key]);

    [Fact]
    public async Task ComposeNeedsNothingFromDeployify()
    {
        var (root, compose, _) = await WriteAsync();

        At(root, "name").ToString().ShouldBe("testproject");
        At(root, "networks", "testproject", "driver").ToString().ShouldBe("bridge");
        compose.ShouldNotContain("external");
        compose.ShouldNotContain("profiles");
        compose.ShouldNotContain("env_file");
        Directory.GetFileSystemEntries(_dir.Path).Length.ShouldBe(2);
    }

    /// <summary>A secret has no value in any file, also when the environment has one, and Compose insists on it.</summary>
    [Fact]
    public async Task Secrets_AreRequiredVariables_WithoutTheirValue()
    {
        var (root, compose, example) = await WriteAsync();

        (compose + example).ShouldNotContain("S3cret");
        At(root, "services", "web", "command")[0].ToString().ShouldBe("${Parameters__pw:?set it in .env}");
        At(root, "services", "web", "environment", "CONN").ToString()
            .ShouldBe("User=${Parameters__user:?set it in .env};Password=${Parameters__pw:?set it in .env}");
        At(root, "services", "web", "environment", "TEXT").ToString().ShouldBe("$$5 $${Parameters__pw}"); // text, not a reference
        example!.ShouldContain("# Secret used by db, web.\nParameters__pw=\n");
        example!.ShouldContain("percent-encoded for a URI");
        example!.ShouldContain("\nParameters__pw_uri=\n");
        example!.ShouldContain("\nParameters__user='bob'\n"); // no secret
    }

    [Fact]
    public async Task ABindMount_IsARequiredVariable()
    {
        var (root, _, example) = await WriteAsync();

        var mount = At(root, "services", "web", "volumes")[0];
        mount["source"].ToString().ShouldBe("${BindMount__1:?set it in .env}");
        mount["target"].ToString().ShouldBe("/realms");
        At(root, "services", "db", "volumes")[0]["source"].ToString().ShouldBe("data");
        example!.ShouldContain("web sees at /realms. It is /src/realms where this file was generated.\nBindMount__1=\n");
    }

    /// <summary>The order of an apply: what the job needs, the job, then the rest.</summary>
    [Fact]
    public async Task ARunOnceJob_RunsBeforeTheServicesThatComeAfterIt()
    {
        _config.ServiceOverrides["migrate"] = new ServiceOverride { RunOnce = true };

        var (root, _, _) = await WriteAsync();

        At(root, "services", "migrate", "restart").ToString().ShouldBe("on-failure:10");
        At(root, "services", "migrate", "depends_on", "db", "condition").ToString().ShouldBe("service_started");
        At(root, "services", "web", "depends_on", "migrate", "condition").ToString().ShouldBe("service_completed_successfully");
        ((YamlMappingNode)At(root, "services", "db")).Children.ContainsKey("depends_on").ShouldBeFalse();
    }

    /// <summary>The token is a setting, not a parameter. Without a value here, the dashboard must not become open to everyone.</summary>
    [Theory]
    [InlineData("t0ken")]
    [InlineData("env:DEPLOYIFY_TEST_NOT_SET")]
    public async Task TheDashboardToken_IsARequiredVariable(string configured)
    {
        _config.DeployDashboard = true;
        _config.Dashboard.BrowserToken = configured;

        var (root, compose, example) = await WriteAsync();

        var environment = At(root, "services", AspireDashboard.ResourceName, "environment");
        environment["DASHBOARD__FRONTEND__AUTHMODE"].ToString().ShouldBe("BrowserToken");
        environment["DASHBOARD__FRONTEND__BROWSERTOKEN"].ToString().ShouldBe("${Parameters__dashboard_token:?set it in .env}");
        (compose + example).ShouldNotContain("t0ken");
    }

    /// <summary>What someone filled in is kept when the files are generated again.</summary>
    [Fact]
    public async Task AnEnvFile_IsNeverTouched_AndAnExampleWithoutUseGoes()
    {
        await WriteAsync();
        var env = Path.Combine(_dir.Path, ".env");
        await File.WriteAllTextAsync(env, "Parameters__pw=mine", Ct);

        var (_, _, example) = await WriteAsync("""{ "resources": { "db": { "type": "container.v0", "image": "postgres:17" } } }""");

        example.ShouldBeNull();
        (await File.ReadAllTextAsync(env, Ct)).ShouldBe("Parameters__pw=mine");
    }

    [Fact]
    public async Task WithheldSecrets_AreNotAskedFor()
    {
        var inner = Substitute.For<IParameterSource>();
        inner.GetValueAsync(default!, default!, Ct).ReturnsForAnyArgs(new ValueTask<string?>("value"));
        var source = new WithheldSecretsParameterSource(inner);

        (await source.GetValueAsync("a", new ParameterInput { Name = "value", Secret = true }, Ct)).ShouldBe("");
        inner.ReceivedCalls().ShouldBeEmpty();
        (await source.GetValueAsync("a", new ParameterInput { Name = "value" }, Ct)).ShouldBe("value");
    }
}
