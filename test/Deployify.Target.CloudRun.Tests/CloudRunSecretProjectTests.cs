using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>
/// Secrets in another project (<c>secrets.gcpSecretManager.projectId</c>): a revision reads them through an alias that
/// the <c>run.googleapis.com/secrets</c> annotation maps to <c>projects/{number}/secrets/{name}</c>.
/// </summary>
public sealed class CloudRunSecretProjectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Secret = "deployify-prod-api-API_KEY";

    private static EnvironmentConfig Config(string? number = "999")
    {
        var config = Fixtures.Config();
        config.Secrets.GcpSecretManager = new GcpSecretManagerConfig { ProjectId = "shop-secrets", ProjectNumber = number };
        return config;
    }

    private static async Task<JsonObject> SpecAsync(FakeProcessRunner fake, EnvironmentConfig config)
    {
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await Fixtures.Target(fake).GenerateAsync(Fixtures.Manifest(), config, dir, Ct);
        return JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "api.service.json"), Ct))!.AsObject();
    }

    private static JsonObject Reference(JsonObject spec)
        => spec["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]!.AsArray()
            .Single(e => (string)e!["name"]! == "API_KEY")!["valueFrom"]!["secretKeyRef"]!.AsObject();

    [Fact]
    public async Task ASecretInAnotherProject_IsReadThroughAnAlias()
    {
        var spec = await SpecAsync(new FakeProcessRunner(), Config());

        var alias = CloudRunManifestGenerator.SecretAlias(Secret);
        ((string)Reference(spec)["name"]!).ShouldBe(alias);
        ((string)spec["spec"]!["template"]!["metadata"]!["annotations"]![CloudRunManifestGenerator.SecretsAnnotation]!)
            .ShouldBe($"{alias}:projects/999/secrets/{Secret}");
        alias.ShouldMatch("^[a-z][a-z0-9-]*$");
    }

    [Fact]
    public async Task ASecretInTheServicesProject_IsReadByItsName()
    {
        var config = Fixtures.Config();
        config.Secrets.GcpSecretManager = new GcpSecretManagerConfig { ProjectId = "shop-prod" };

        var spec = await SpecAsync(new FakeProcessRunner(), config);

        ((string)Reference(spec)["name"]!).ShouldBe(Secret);
        spec["spec"]!["template"]!["metadata"]!["annotations"]!.AsObject().ContainsKey(CloudRunManifestGenerator.SecretsAnnotation).ShouldBeFalse();
    }

    [Fact]
    public async Task TheDeployedRevision_PinsTheVersion_ThroughTheAlias()
    {
        var spec = await SpecAsync(new FakeProcessRunner(), Config());

        var deployed = CloudRunManifestGenerator.ForDeploy(spec, new Dictionary<string, string> { [Secret] = "7" }, stableRevision: null);

        ((string)Reference(deployed)["key"]!).ShouldBe("7");
        ((string)Reference(deployed)["name"]!).ShouldBe(CloudRunManifestGenerator.SecretAlias(Secret));
    }

    [Fact]
    public async Task TheNumber_IsLookedUp_WhenNotSet()
    {
        var fake = new FakeProcessRunner().When(["projects", "describe", "shop-secrets"], Fixtures.Ok("424242"));

        var spec = await SpecAsync(fake, Config(number: null));

        ((string)spec["spec"]!["template"]!["metadata"]!["annotations"]![CloudRunManifestGenerator.SecretsAnnotation]!)
            .ShouldContain(":projects/424242/secrets/");
    }

    [Fact]
    public async Task AnUnknownNumber_StopsGenerate_NamingTheSetting()
    {
        var fake = new FakeProcessRunner().When(["projects", "describe"], new Core.Processes.ProcessResult(1, "", "PERMISSION_DENIED"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => SpecAsync(fake, Config(number: null)));

        ex.Message.ShouldContain("secrets.gcpSecretManager.projectNumber");
    }

    [Fact]
    public async Task ARunOnceJob_ReadsThemThroughTheAliasToo()
    {
        var config = Config();
        config.ServiceOverrides["migrate"] = new ServiceOverride { RunOnce = true };
        var manifest = Fixtures.Manifest();
        manifest.Resources["migrate"] = new AspireResource
        {
            Type = "project.v0", Path = "Migrate/Migrate.csproj", Env = new Dictionary<string, string> { ["API_KEY"] = "{api-key.value}" }
        };
        var dir = Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var fake = new FakeProcessRunner()
            .When(["secrets", "versions", "access"], new Core.Processes.ProcessResult(1, "", "NOT_FOUND"))
            .When(["secrets", "versions", "add"], Fixtures.Ok("projects/999/secrets/s/versions/4"))
            .When(["services", "describe"], new Core.Processes.ProcessResult(1, "", "NOT_FOUND"))
            .When(["jobs", "describe"], new Core.Processes.ProcessResult(1, "", "NOT_FOUND"))
            .When(["jobs", "execute"], Fixtures.Ok("""{"metadata":{"name":"migrate-x"}}"""))
            .When(["executions", "describe"], Fixtures.Ok("""{"status":{"succeededCount":1,"conditions":[{"type":"Completed","status":"True"}]}}"""));

        var result = await Fixtures.Target(fake).RunJobAsync(new Core.Interfaces.JobRunRequest
        {
            Manifest = manifest.WithInferredReferences().WithJobs(config).ForJob("migrate"),
            Config = config, OutputDirectory = dir, Job = "migrate", Timeout = TimeSpan.FromMinutes(5)
        }, Ct);

        result.Success.ShouldBeTrue(result.Detail);
        var spec = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dir, "jobs", "migrate.job.json"), Ct))!;
        var secret = "deployify-prod-migrate-API_KEY";
        ((string)spec["spec"]!["template"]!["metadata"]!["annotations"]![CloudRunManifestGenerator.SecretsAnnotation]!)
            .ShouldBe($"{CloudRunManifestGenerator.SecretAlias(secret)}:projects/999/secrets/{secret}");
        var reference = spec["spec"]!["template"]!["spec"]!["template"]!["spec"]!["containers"]![0]!["env"]![0]!["valueFrom"]!["secretKeyRef"]!;
        ((string)reference["name"]!).ShouldBe(CloudRunManifestGenerator.SecretAlias(secret));
        ((string)reference["key"]!).ShouldBe("4");
    }
}
