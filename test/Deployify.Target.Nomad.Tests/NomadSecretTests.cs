using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Secret parameters are read from Nomad Variables by a template block, never written to the job file.</summary>
public sealed class NomadSecretTests
{
    private const string ManifestJson = """
        {
          "resources": {
            "pg-password": {
              "type": "parameter.v0",
              "value": "{pg-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "pg": {
              "type": "container.v0",
              "image": "docker.io/library/postgres:17",
              "connectionString": "Host={pg.bindings.tcp.host};Password={pg-password.value};Opt=a$b",
              "env": { "POSTGRES_PASSWORD": "{pg-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } }
            },
            "api": {
              "type": "container.v0",
              "image": "api:1",
              "env": { "ConnectionStrings__db": "{pg.connectionString}", "PLAIN": "hello" },
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 } }
            }
          }
        }
        """;

    private const string Secret = "S3cret-pw";

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>(ManifestJson)!;

    private readonly JobGenerator _sut = new(NullLogger<JobGenerator>.Instance);

    private static EnvironmentConfig Config()
    {
        var config = Fixtures.NomadConfig();
        config.Parameters["pg-password"] = Secret;
        return config;
    }

    [Fact]
    public async Task Job_HasTemplateAndNoSecret()
    {
        using var dir = new TempDir();
        var config = Config();
        var api = (await _sut.GenerateAsync(Manifest(), config, TestContext.Current.CancellationToken)).Single(j => j.Name == "api");

        var file = await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(api, config, dir.Path, TestContext.Current.CancellationToken));

        file.Text.ShouldNotContain(Secret);
        var template = file.Template().ShouldNotBeNull();
        var data = (string)template["EmbeddedTmpl"]!;
        data.ShouldContain("nomadVar \"nomad/jobs/api\"");
        // The revision of the secrets is filled in when the job is planned or submitted.
        data.ShouldContain("ConnectionStrings__db={{ (index . \"@@deployify-secrets-rev@@__ConnectionStrings__db\").Value | replaceAll \"@@deployify-svc:pg@@\" $svc0 | toJSON }}");
        ((bool?)template["Envvars"]).ShouldBe(true);
        ((string?)template["DestPath"]).ShouldBe("secrets/deployify.env");
        ((string?)file.Env()!["PLAIN"]).ShouldBe("hello");
        file.Env()!.ContainsKey("ConnectionStrings__db").ShouldBeFalse();
    }

    [Fact]
    public async Task Generate_KeepsSecretValuesForApply()
    {
        var api = (await _sut.GenerateAsync(Manifest(), Config(), TestContext.Current.CancellationToken)).Single(j => j.Name == "api");

        api.SecretEnv["ConnectionStrings__db"].ToString().ShouldBe($"Host=@@deployify-svc:pg@@;Password={Secret};Opt=a$b");
        api.Env.Keys.ShouldBe(new[] { "PLAIN" });
    }

    [Fact]
    public async Task Job_WithoutSecrets_HasNoTemplate()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig();
        var job = (await _sut.GenerateAsync(Fixtures.SingleService(), config, TestContext.Current.CancellationToken))[0];

        var file = await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(job, config, dir.Path, TestContext.Current.CancellationToken));

        file.Template().ShouldBeNull();
        file.Text.ShouldNotContain("nomadVar");
    }

    [Fact]
    public void TemplateData_ListsKeysInOrder_AsQuotedValues()
    {
        // toJSON writes each value as a quoted string, so Nomad's env file reader takes a #, a quote
        // or a newline in it as it is.
        NomadVariables.TemplateData("api", new[] { "B", "A.1" }).ShouldBe(
            "{{ with nomadVar \"nomad/jobs/api\" -}}\n" +
            "A.1={{ (index . \"@@deployify-secrets-rev@@__A.1\").Value | toJSON }}\n" +
            "B={{ (index . \"@@deployify-secrets-rev@@__B\").Value | toJSON }}\n" +
            "{{- end }}\n");
    }

    [Theory]
    [InlineData("A-1")]
    [InlineData("1A")]
    [InlineData("A B")]
    [InlineData("ConnectionStrings:db")]
    public void TemplateData_RefusesANameNomadCantReadFromAnEnvFile(string key)
        => Should.Throw<System.InvalidOperationException>(() => NomadVariables.TemplateData("api", new[] { key }))
            .Message.ShouldContain($"'{key}'");

    [Fact]
    public void JobPath_IsUnderNomadJobs()
    {
        NomadVariables.JobPath("api").ShouldBe("nomad/jobs/api");
    }
}
