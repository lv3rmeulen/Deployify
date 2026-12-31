using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>Apply creates the resource group, Log Analytics workspace and environment when they're missing.</summary>
public sealed class AcaEnvironmentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ProcessResult NotFound =
        new(3, "", "(ResourceNotFound) The Resource 'Microsoft.App/managedEnvironments/test-env' under resource group 'test-rg' was not found.");

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };

    private static FakeProcessRunner Deploys(FakeProcessRunner fake)
        => fake
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["containerapp", "create"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/x"}""", ""));

    [Fact]
    public async Task ExistingEnvironment_IsLeftAlone()
    {
        var fake = new FakeProcessRunner();
        var cfg = new AcaTargetConfig { ResourceGroup = "test-rg", EnvironmentName = "test-env" };

        (await new AcaCliClient(cfg, NullLogger.Instance, fake).EnsureEnvironmentAsync(Ct)).ShouldBeFalse();

        fake.Calls.ShouldHaveSingleItem().Args.Take(3).ShouldBe(["containerapp", "env", "show"]);
    }

    [Fact]
    public async Task MissingEverything_CreatesGroupWorkspaceAndEnvironment_InTheConfiguredLocation()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "env", "show"], NotFound)
            .When(["group", "exists"], new ProcessResult(0, "false\n", ""))
            .When(["workspace", "show"], new ProcessResult(3, "", "(ResourceGroupNotFound) Resource group 'test-rg' could not be found."))
            .When(["workspace", "create"], new ProcessResult(0, "11111111-2222-3333-4444-555555555555\n", ""))
            .When(["workspace", "get-shared-keys"], new ProcessResult(0, "s3cr3tKey==\n", ""));
        var cfg = new AcaTargetConfig
        {
            SubscriptionId = "sub-1", ResourceGroup = "test-rg", EnvironmentName = "test-env",
            LogAnalyticsWorkspaceName = "test-logs", Location = "westeurope"
        };

        (await new AcaCliClient(cfg, NullLogger.Instance, fake).EnsureEnvironmentAsync(Ct)).ShouldBeTrue();

        var group = fake.Single("group", "create").Args.ToList();
        group[group.IndexOf("--location") + 1].ShouldBe("westeurope");
        group.ShouldContain("deployify-managed-by=deployify");

        var workspace = fake.Single("workspace", "create").Args.ToList();
        workspace[workspace.IndexOf("--workspace-name") + 1].ShouldBe("test-logs");

        fake.Single("workspace", "get-shared-keys").Sensitive.ShouldBeTrue();

        var create = fake.Single("containerapp", "env", "create");
        create.Sensitive.ShouldBeTrue();
        var env = create.Args.ToList();
        env[env.IndexOf("--name") + 1].ShouldBe("test-env");
        env[env.IndexOf("--location") + 1].ShouldBe("westeurope");
        env[env.IndexOf("--logs-workspace-id") + 1].ShouldBe("11111111-2222-3333-4444-555555555555");
        env[env.IndexOf("--logs-workspace-key") + 1].ShouldBe("s3cr3tKey==");

        // In this order, and every call with the subscription last.
        fake.Calls.Select(c => string.Join(' ', c.Args.Take(4))).ShouldBe(
        [
            "containerapp env show --name", "group exists --name test-rg", "group create --name test-rg",
            "monitor log-analytics workspace show", "monitor log-analytics workspace create",
            "monitor log-analytics workspace get-shared-keys", "containerapp env create --name"
        ]);
        fake.Calls.ShouldAllBe(c => c.Args[c.Args.Count - 1] == "sub-1");
    }

    [Fact]
    public async Task ExistingGroupAndWorkspace_AreReused()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "env", "show"], NotFound)
            .When(["group", "exists"], new ProcessResult(0, "true\n", ""))
            .When(["workspace", "show"], new ProcessResult(0, "abc-workspace\n", ""))
            .When(["workspace", "get-shared-keys"], new ProcessResult(0, "key\n", ""));

        await new AcaCliClient(new AcaTargetConfig(), NullLogger.Instance, fake).EnsureEnvironmentAsync(Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("group") && c.Args.Contains("create"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("workspace") && c.Args.Contains("create"));
        var env = fake.Single("containerapp", "env", "create").Args.ToList();
        env[env.IndexOf("--logs-workspace-id") + 1].ShouldBe("abc-workspace");
    }

    [Fact]
    public async Task AzureUnreachable_IsAnError_NotAMissingEnvironment()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "env", "show"], new ProcessResult(1, "", "ERROR: Please run 'az login' to setup account."));

        var ex = await Should.ThrowAsync<System.InvalidOperationException>(
            () => new AcaCliClient(new AcaTargetConfig(), NullLogger.Instance, fake).EnsureEnvironmentAsync(Ct));

        ex.Message.ShouldContain("az login");
        fake.Calls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task FailedEnvironmentCreate_DoesNotLeakTheKey()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "env", "show"], NotFound)
            .When(["group", "exists"], new ProcessResult(0, "true\n", ""))
            .When(["workspace", "show"], new ProcessResult(0, "ws\n", ""))
            .When(["workspace", "get-shared-keys"], new ProcessResult(0, "s3cr3tKey==\n", ""))
            .When(["containerapp", "env", "create"],
                new ProcessResult(1, "", "ERROR: (MaxNumberOfRegionalEnvironmentsInSubExceeded) Too many environments.\nlogs key: s3cr3tKey=="));

        var ex = await Should.ThrowAsync<System.InvalidOperationException>(
            () => new AcaCliClient(new AcaTargetConfig(), NullLogger.Instance, fake).EnsureEnvironmentAsync(Ct));

        ex.Message.ShouldContain("MaxNumberOfRegionalEnvironmentsInSubExceeded");
        ex.Message.ShouldNotContain("s3cr3tKey");
    }

    [Fact]
    public async Task Apply_CreatesTheEnvironmentOnce_BeforeTheFirstApp()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Deploys(new FakeProcessRunner()
            .When(["containerapp", "env", "show"], NotFound)
            .When(["group", "exists"], new ProcessResult(0, "true\n", ""))
            .When(["workspace", "show"], new ProcessResult(0, "ws\n", ""))
            .When(["workspace", "get-shared-keys"], new ProcessResult(0, "key\n", "")));
        var target = Target(fake);
        var config = AcaFixtures.AcaConfig();
        var manifest = AcaFixtures.SimpleManifest();
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        var results = await target.ApplyAsync(manifest, config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        results.Count.ShouldBeGreaterThan(1);
        fake.Calls.Count(c => c.Args.Contains("env") && c.Args.Contains("create")).ShouldBe(1);
        var envCreate = fake.Calls.FindIndex(c => c.Args.Contains("env") && c.Args.Contains("create"));
        var firstApp = fake.Calls.FindIndex(c => c.Args.Take(2).SequenceEqual(["containerapp", "create"]));
        envCreate.ShouldBeLessThan(firstApp);
    }

    [Fact]
    public async Task Apply_EnvironmentFailure_FailsTheApp_WithoutDeployingIt()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Deploys(new FakeProcessRunner()
            .When(["containerapp", "env", "show"], new ProcessResult(1, "", "ERROR: AuthorizationFailed")));
        var target = Target(fake);
        var config = AcaFixtures.AcaConfig();
        var manifest = AcaFixtures.SimpleManifest();
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        var results = await target.ApplyAsync(manifest, config, dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("AuthorizationFailed"));
        fake.Calls.ShouldNotContain(c => c.Args.Take(2).SequenceEqual(new[] { "containerapp", "create" }));
    }
}
