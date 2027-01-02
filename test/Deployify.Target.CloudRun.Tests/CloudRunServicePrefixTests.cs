using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>
/// <c>cloudrun.servicePrefix</c>: environments that share a project and region (PR environments next to
/// their base) each run their own services, and never deploy over another environment's.
/// </summary>
public sealed class CloudRunServicePrefixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Resource(string name, string env, string? service = null)
        => JsonSerializer.Serialize(new
        {
            metadata = new
            {
                name,
                labels = service is null
                    ? (object)new Dictionary<string, string> { ["deployify-managed-by"] = "deployify", ["deployify-env"] = env }
                    : new Dictionary<string, string> { ["deployify-managed-by"] = "deployify", ["deployify-env"] = env, ["deployify-service"] = service }
            }
        });

    private static EnvironmentConfig PrConfig()
    {
        var config = Fixtures.Config();
        config.Name = "pr-42";
        config.TargetConfig["cloudrun"] = JsonSerializer.SerializeToElement(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1", servicePrefix = "pr-42"
        });
        return config;
    }

    [Theory]
    [InlineData(null, "api", "api")]
    [InlineData("pr-42", "api", "pr-42-api")]
    [InlineData("PR_42", "api", "pr-42-api")]
    [InlineData("42", "api", "s-42-api")]
    public void Resource_IsThePrefixAndTheService(string? prefix, string service, string name)
        => CloudRunNames.Resource(prefix, service).ShouldBe(name);

    [Fact]
    public void Resource_StaysWithinTheLimit_AndLongNamesStayApart()
    {
        var a = CloudRunNames.Resource("pr-1234567890", new string('a', 40) + "-one");
        var b = CloudRunNames.Resource("pr-1234567890", new string('a', 40) + "-two");

        a.Length.ShouldBeLessThanOrEqualTo(CloudRunNames.MaxLength);
        a.ShouldNotBe(b);
        CloudRunNames.Service("pr-1234567890", a, new string('a', 40) + "-one").ShouldBe(new string('a', 40) + "-one");
    }

    [Theory]
    [InlineData(null, "api", null, "api")]
    [InlineData(null, "pr-42-api", "api", null)] // a PR environment's, seen from its base
    [InlineData("pr-42", "pr-42-api", "api", "api")]
    [InlineData("pr-42", "pr-42-api", null, "api")] // from before the service label
    [InlineData("pr-42", "api", "api", null)] // the base's, seen from a PR environment
    public void Service_IsOnlyThisPrefixs(string? prefix, string name, string? label, string? service)
        => CloudRunNames.Service(prefix, name, label).ShouldBe(service);

    [Fact]
    public async Task Spec_NamesThePrefixedService_AndCallsOthersAtTheirPrefixedAddress()
    {
        var config = PrConfig();
        var cfg = CloudRunDeploymentTarget.GetConfig(config);
        var services = await new CloudRunManifestGenerator().GenerateAsync(Fixtures.Manifest(), config, cfg, "123456", Ct);
        var api = services.Single(s => s.Name == "api");
        var web = services.Single(s => s.Name == "web");

        var spec = CloudRunManifestGenerator.BuildSpec(api, cfg, "deployify-pr-42");

        ((string)spec["metadata"]!["name"]!).ShouldBe("pr-42-api");
        ((string)spec["metadata"]!["labels"]!["deployify-service"]!).ShouldBe("api");
        spec["spec"]!["template"]!["metadata"]!["labels"]!.AsObject().ContainsKey("deployify-service").ShouldBeFalse();
        web.Env["services__api__http__0"].ShouldBe("https://pr-42-api-123456.europe-west1.run.app");
    }

    [Fact]
    public async Task Apply_RefusesAServiceOfAnotherEnvironment_BeforeChangingAnything()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "describe"], Fixtures.Ok(Resource("api", "prod")));
        var target = Fixtures.Target(fake);
        var config = Fixtures.Config();
        config.Name = "pr-42"; // no prefix: the same names as prod
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir, Ct);

        results.ShouldAllBe(r => !r.Success);
        results[0].Error!.ShouldContain("'prod'");
        results[0].Error!.ShouldContain("--cloudrun-service-prefix");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("replace"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("secrets"));
    }

    [Fact]
    public async Task Apply_RefusesAServiceDeployifyDidntDeploy()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "describe"], Fixtures.Ok("""{"metadata":{"name":"api","labels":{"team":"data"}}}"""));
        var target = Fixtures.Target(fake);
        var config = Fixtures.Config();
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("no deployify-managed-by label"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("replace"));
    }

    [Fact]
    public async Task Apply_WithAPrefix_ReplacesAndGrantsThePrefixedServices()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "describe"], new ProcessResult(1, "", "ERROR: NOT_FOUND: service not found"))
            .When(["secrets", "versions", "access"], new ProcessResult(1, "", "NOT_FOUND"))
            .When(["secrets", "versions", "add"], Fixtures.Ok("projects/1/secrets/s/versions/1\n"))
            .When(["jobs", "list"], Fixtures.Ok("[]"))
            .When(["services", "replace"], Fixtures.Ok(Fixtures.Service(1, 1, "pr-42-api-1", "pr-42-api-1")));
        var target = Fixtures.Target(fake);
        var config = PrConfig();
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir, Ct);

        results.ShouldAllBe(r => r.Success, string.Join("; ", results.Select(r => r.Error)));
        results.Select(r => r.ServiceName).ShouldBe(["api", "web"], ignoreOrder: true);
        fake.Calls.Where(c => c.Args.Contains("describe") && c.Args.Contains("services")).Select(c => c.Args[3])
            .ShouldBe(["pr-42-api", "pr-42-web"], ignoreOrder: true);
        fake.Calls.Where(c => c.Args.Contains("add-iam-policy-binding")).Select(c => c.Args[3])
            .ShouldBe(["pr-42-api", "pr-42-web"], ignoreOrder: true);
    }

    [Fact]
    public async Task ListManaged_FromAPrEnvironment_ListsOnlyItsOwn_ByTheirAspireNames()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "list"], Fixtures.Ok($"[{Resource("api", "prod")},{Resource("pr-42-api", "pr-42", "api")}]"))
            .When(["jobs", "list"], Fixtures.Ok("[]"));

        var managed = await Fixtures.Target(fake).ListManagedAsync(PrConfig(), Ct);

        managed.Select(m => (m.Name, m.Environment)).ShouldBe([("api", "pr-42")]);
    }

    [Fact]
    public async Task ListManaged_FromTheBase_LeavesThePrEnvironmentsOut()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "list"], Fixtures.Ok($"[{Resource("api", "prod")},{Resource("pr-42-api", "pr-42", "api")}]"))
            .When(["jobs", "list"], Fixtures.Ok("[]"));

        var managed = await Fixtures.Target(fake).ListManagedAsync(Fixtures.Config(), Ct);

        managed.Select(m => (m.Name, m.Environment)).ShouldBe([("api", "prod")]);
    }

    [Fact]
    public async Task Destroy_OfAPrEnvironment_DeletesItsOwnServiceOnly()
    {
        var fake = new FakeProcessRunner()
            .When(["jobs", "describe"], new ProcessResult(1, "", "ERROR: NOT_FOUND"));

        await Fixtures.Target(fake).DeleteServiceAsync(PrConfig(), "api", new Core.Interfaces.DeleteOptions { KeepSecrets = true }, Ct);

        fake.Single("services", "delete").Args[3].ShouldBe("pr-42-api");
    }
}
