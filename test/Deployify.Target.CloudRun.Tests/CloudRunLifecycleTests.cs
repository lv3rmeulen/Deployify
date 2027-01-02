using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>The Cloud Run jobs that run-once projects leave between runs, in destroy, prune and apply.</summary>
public sealed class CloudRunLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Prod = """{"deployify-managed-by":"deployify","deployify-env":"prod"}""";

    private static string Resource(string name, string labels)
        => "{\"metadata\":{\"name\":\"" + name + "\",\"labels\":" + labels + "}}";

    [Fact]
    public async Task ListManaged_IncludesLabelledJobs_OnceEach()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "list"], Fixtures.Ok($"[{Resource("api", Prod)}]"))
            .When(["jobs", "list"], Fixtures.Ok($"[{Resource("migrate", Prod)},{Resource("api", Prod)}]"));

        var managed = await Fixtures.Target(fake).ListManagedAsync(Fixtures.Config(), Ct);

        managed.Select(m => (m.Name, m.Environment)).ShouldBe([("api", "prod"), ("migrate", "prod")]);
        fake.Single("jobs", "list").Args.ShouldContain("metadata.labels.deployify-managed-by=deployify");
    }

    [Theory]
    [InlineData("Production", "production")]
    [InlineData("prod.eu", "prod-eu")]
    [InlineData("PR_42", "pr_42")]
    public async Task ListManaged_GivesThisEnvironmentsServices_ItsRealName(string environment, string label)
    {
        // Destroy and prune compare the environment with its real name: with the label's, every service
        // looked like another environment's, and nothing was deleted.
        var labels = $"{{\"deployify-managed-by\":\"deployify\",\"deployify-env\":\"{label}\"}}";
        var other = """{"deployify-managed-by":"deployify","deployify-env":"staging"}""";
        var fake = new FakeProcessRunner()
            .When(["services", "list"], Fixtures.Ok($"[{Resource("api", labels)},{Resource("web", other)}]"))
            .When(["jobs", "list"], Fixtures.Ok($"[{Resource("migrate", labels)}]"));
        var config = Fixtures.Config();
        config.Name = environment;

        var managed = await Fixtures.Target(fake).ListManagedAsync(config, Ct);

        managed.Select(m => (m.Name, m.Environment)).ShouldBe([("api", environment), ("web", "staging"), ("migrate", environment)]);
        var plan = Core.Lifecycle.RemovalPlanner.Build(["api", "migrate"],
            new Core.State.EnvironmentInventory { Resources = [new() { Name = "api" }, new() { Name = "migrate" }] }, managed, environment);
        plan.ToDelete.ShouldBe(["api", "migrate"], ignoreOrder: true);
        plan.OtherEnvironment.ShouldBeEmpty();
    }

    [Fact]
    public async Task ListManaged_Throws_WhenJobsCantBeListed()
    {
        var fake = new FakeProcessRunner()
            .When(["services", "list"], Fixtures.Ok("[]"))
            .When(["jobs", "list"], new ProcessResult(1, "", "PERMISSION_DENIED"));

        await Should.ThrowAsync<InvalidOperationException>(() => Fixtures.Target(fake).ListManagedAsync(Fixtures.Config(), Ct));
    }

    [Theory]
    [InlineData(Prod, true)]
    [InlineData("""{"deployify-managed-by":"deployify"}""", true)]
    [InlineData("""{"deployify-managed-by":"deployify","deployify-env":"staging"}""", false)]
    [InlineData("""{"team":"data"}""", false)]
    public async Task Delete_DeletesThisEnvironmentsJobOfTheName(string labels, bool deleted)
    {
        var fake = new FakeProcessRunner().When(["jobs", "describe"], Fixtures.Ok(Resource("migrate", labels)));

        await Fixtures.Target(fake).DeleteServiceAsync(Fixtures.Config(), "migrate", new DeleteOptions { KeepSecrets = true }, Ct);

        fake.Calls.Any(c => c.Args.Contains("jobs") && c.Args.Contains("delete")).ShouldBe(deleted);
    }

    [Fact]
    public async Task Delete_WithoutAJob_DeletesOnlyTheService()
    {
        var fake = new FakeProcessRunner().When(["jobs", "describe"], new ProcessResult(1, "", "ERROR: NOT_FOUND: job not found"));

        await Fixtures.Target(fake).DeleteServiceAsync(Fixtures.Config(), "api", new DeleteOptions { KeepSecrets = true }, Ct);

        fake.Calls.ShouldContain(c => c.Args.Contains("services") && c.Args.Contains("delete"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("jobs") && c.Args.Contains("delete"));
    }

    [Fact]
    public async Task Apply_DeletesTheJobOfAProjectThatBecameAService_AndListsJobsOnce()
    {
        var fake = new FakeProcessRunner()
            .When(["secrets", "versions", "access"], new ProcessResult(1, "", "NOT_FOUND"))
            .When(["secrets", "versions", "add"], Fixtures.Ok("projects/1/secrets/s/versions/4\n"))
            .When(["jobs", "list"], Fixtures.Ok($"[{Resource("api", Prod)},{Resource("web", """{"deployify-managed-by":"deployify","deployify-env":"staging"}""")}]"))
            .When(["services", "replace"], Fixtures.Ok(Fixtures.Service(1, 1, "api-1", "api-1")));
        var target = Fixtures.Target(fake);
        var config = Fixtures.Config();
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir, Ct);

        await target.ApplyAsync(Fixtures.Manifest(), config, dir, Ct);

        var delete = fake.Calls.Where(c => c.Args.Contains("jobs") && c.Args.Contains("delete")).ShouldHaveSingleItem().Args;
        delete.ShouldContain("api");
        fake.Calls.Count(c => c.Args.Contains("jobs") && c.Args.Contains("list")).ShouldBe(1);
    }
}
