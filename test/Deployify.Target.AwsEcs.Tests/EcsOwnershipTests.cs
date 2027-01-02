using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>Prune, destroy and run-once jobs only remove services Deployify made for this environment.</summary>
public sealed class EcsOwnershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string json) => new(0, json, "");

    private static EcsDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake, JobPollDelay = (_, _) => Task.CompletedTask };

    private static string Svc(string name, string? env, bool managed = true)
    {
        var tags = !managed ? "[]"
            : env is null ? """[{"key":"deployify-managed-by","value":"deployify"}]"""
            : $$"""[{"key":"deployify-managed-by","value":"deployify"},{"key":"deployify-env","value":"{{env}}"}]""";
        return $$"""{"serviceName":"{{name}}","serviceArn":"arn:aws:ecs:us-east-1:1:service/test-cluster/{{name}}","status":"ACTIVE","tags":{{tags}}}""";
    }

    private static FakeProcessRunner Cluster(params string[] services)
    {
        var names = services.Select(s => s.Split("\"serviceName\":\"")[1].Split('"')[0]);
        return new FakeProcessRunner()
            .When(["list-services"], Ok($$"""{"serviceArns":[{{string.Join(",", names.Select(n => $"\"arn:aws:ecs:us-east-1:1:service/test-cluster/{n}\""))}}]}"""))
            .When(["describe-services"], Ok($$"""{"services":[{{string.Join(",", services)}}],"failures":[]}"""));
    }

    private static EnvironmentConfig Env(string? name)
    {
        var config = EcsFixtures.EcsConfigWithSubnets();
        config.Name = name;
        return config;
    }

    [Fact]
    public async Task ServicesWithoutAnEnvironmentTag_AreNotAnyNamedEnvironmentsToRemove()
    {
        var fake = Cluster(Svc("api", "prod"), Svc("old-api", env: null));

        var managed = await Target(fake).ListManagedAsync(Env("prod"), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }

    [Fact]
    public async Task Diff_DoesNotListAServiceWithoutAnEnvironmentTag_AsRemoved()
    {
        using var dir = new EcsFixtures.TempDir();
        var fake = Cluster(Svc("myapp", "prod"), Svc("old-api", env: null), Svc("gone", "prod"));

        var diff = await Target(fake).DiffAsync(EcsFixtures.SingleService("myapp"), Env("prod"), dir.Path, Ct);

        diff.Where(d => d.Kind == DiffKind.Removed).Select(d => d.ServiceName).ShouldBe(["gone"]);
    }

    [Fact]
    public async Task AnEnvironmentWithoutAName_StillSeesThem()
    {
        var fake = Cluster(Svc("old-api", env: null));

        (await Target(fake).ListManagedAsync(Env(null), Ct)).Select(m => m.Name).ShouldBe(["old-api"]);
    }

    private static async Task<(JobRunResult Result, FakeProcessRunner Fake, string Progress)> RunJobAsync(string existingService)
    {
        var dir = System.IO.Directory.CreateTempSubdirectory("deployify-jobs-").FullName;
        var config = Env("prod");
        config.ServiceOverrides["worker"] = new ServiceOverride { RunOnce = true };
        var manifest = EcsFixtures.SimpleManifest().WithInferredReferences().WithJobs(config).ForJob("worker");
        var fake = new FakeProcessRunner()
            .When(["describe-services"], Ok($$"""{"services":[{{existingService}}],"failures":[]}"""))
            .When(["describe-clusters"], Ok("""{"clusters":[{"status":"ACTIVE"}]}"""))
            .When(["register-task-definition"], Ok("""{"taskDefinition":{"taskDefinitionArn":"arn:td/worker:3"}}"""))
            .When(["run-task"], Ok("""{"tasks":[{"taskArn":"arn:aws:ecs:us-east-1:1:task/test-cluster/abc"}],"failures":[]}"""))
            .When(["describe-tasks"], Ok("""{"tasks":[{"lastStatus":"STOPPED","containers":[{"name":"worker","exitCode":0}]}]}"""));
        var progress = new System.Text.StringBuilder();
        var result = await Target(fake).RunJobAsync(new JobRunRequest
        {
            Manifest = manifest, Config = config, OutputDirectory = dir, Job = "worker", OnProgress = m => progress.AppendLine(m)
        }, Ct);
        return (result, fake, progress.ToString());
    }

    [Fact]
    public async Task AJob_RemovesTheServiceItRanAsBefore_WhenItIsThisEnvironments()
    {
        var (result, fake, _) = await RunJobAsync(Svc("worker", "prod"));

        result.Success.ShouldBeTrue(result.Detail);
        fake.Single("delete-service").ShouldNotBeNull();
    }

    [Theory]
    [InlineData(null, false)] // made by hand
    [InlineData("staging", true)] // another environment's
    [InlineData(null, true)] // Deployify's, but its environment isn't known
    public async Task AJob_LeavesAServiceOfItsNameAlone_WhenItIsNotThisEnvironments(string? env, bool managed)
    {
        var (result, fake, progress) = await RunJobAsync(Svc("worker", env, managed));

        result.Success.ShouldBeTrue(result.Detail);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete-service"));
        progress.ShouldContain("isn't Deployify's for this environment");
    }
}
