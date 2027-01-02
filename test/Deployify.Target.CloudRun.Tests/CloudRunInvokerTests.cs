using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary><c>cloudrun.allowUnauthenticated</c>: the <c>allUsers</c> Cloud Run Invoker binding, both ways.</summary>
public sealed class CloudRunInvokerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeProcessRunner Fake()
        => new FakeProcessRunner()
            .When(["secrets", "versions", "access"], new ProcessResult(1, "", "NOT_FOUND"))
            .When(["secrets", "versions", "add"], Fixtures.Ok("projects/1/secrets/s/versions/1"))
            .When(["jobs", "list"], Fixtures.Ok("[]"))
            .When(["services", "replace"], Fixtures.Ok(Fixtures.Service(1, 1, "api-1", "api-1")));

    private static EnvironmentConfig Config(bool allow)
    {
        var config = Fixtures.Config();
        config.TargetConfig["cloudrun"] = JsonSerializer.SerializeToElement(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1", allowUnauthenticated = allow
        });
        return config;
    }

    private static async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(FakeProcessRunner fake, EnvironmentConfig config)
    {
        var target = Fixtures.Target(fake);
        var dir = Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName;
        await target.GenerateAsync(Fixtures.Manifest(), config, dir, Ct);
        return await target.ApplyAsync(Fixtures.Manifest(), config, dir, Ct);
    }

    [Fact]
    public async Task Allowed_GrantsAllUsers()
    {
        var fake = Fake();

        var results = await ApplyAsync(fake, Config(allow: true));

        results.ShouldAllBe(r => r.Success);
        fake.Calls.Count(c => c.Args.Contains("add-iam-policy-binding") && c.Args.Contains("allUsers")).ShouldBe(2);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("remove-iam-policy-binding"));
    }

    [Fact]
    public async Task NotAllowed_TakesTheRoleFromAllUsersAgain()
    {
        var fake = Fake();

        var results = await ApplyAsync(fake, Config(allow: false));

        results.ShouldAllBe(r => r.Success);
        fake.Calls.Count(c => c.Args.Contains("remove-iam-policy-binding") && c.Args.Contains("allUsers") && c.Args.Contains("roles/run.invoker"))
            .ShouldBe(2);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("add-iam-policy-binding"));
    }

    [Fact]
    public async Task NotAllowed_WithNoBindingToTake_IsFine()
    {
        var fake = Fake().When(["remove-iam-policy-binding"],
            new ProcessResult(1, "", "ERROR: Policy binding with the specified principal, role, and condition not found!"));

        (await ApplyAsync(fake, Config(allow: false))).ShouldAllBe(r => r.Success);
    }

    [Fact]
    public async Task NotAllowed_WhenTheRoleCantBeTaken_FailsTheDeploy()
    {
        var fake = Fake().When(["remove-iam-policy-binding"], new ProcessResult(1, "", "PERMISSION_DENIED: run.services.setIamPolicy"));

        var results = await ApplyAsync(fake, Config(allow: false));

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("may still let unauthenticated callers in"));
    }

    [Fact]
    public async Task Allowed_WhenAPolicyForbidsAllUsers_FailsTheDeploy()
    {
        var fake = Fake().When(["add-iam-policy-binding"],
            new ProcessResult(1, "", "FAILED_PRECONDITION: One or more users named in the policy do not belong to a permitted customer."));

        var results = await ApplyAsync(fake, Config(allow: true));

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("allowUnauthenticated to false"));
    }
}
