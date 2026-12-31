using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>The exact az command lines, checked through a fake process runner.</summary>
public sealed class AcaCliArgumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Subscription_IsAppendedOnlyWhenSet()
    {
        var fake = new FakeProcessRunner();
        new AcaCliClient(new AcaTargetConfig { SubscriptionId = "sub-1" }, NullLogger.Instance, fake)
            .BuildArgs("containerapp", "list").ShouldBe(["containerapp", "list", "--subscription", "sub-1"]);
        new AcaCliClient(new AcaTargetConfig { SubscriptionId = " " }, NullLogger.Instance, fake)
            .BuildArgs("containerapp", "list").ShouldBe(["containerapp", "list"]);
    }

    [Fact]
    public async Task Subscription_FollowsTheCommand_OnEveryCall()
    {
        // az reads its first argument as the command: a leading --subscription makes it fail.
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["containerapp", "create"], new ProcessResult(0, "{\"id\":\"/subs/x/apps/api\"}", ""));
        var client = new AcaCliClient(new AcaTargetConfig { SubscriptionId = "sub-1", ResourceGroup = "rg", EnvironmentName = "env" },
            NullLogger.Instance, fake);

        await client.DeployAppAsync("api.containerapp.json", "api", Ct);

        fake.Calls.Count.ShouldBeGreaterThan(1);
        fake.Calls.ShouldAllBe(c => c.Args[0] != "--subscription" && c.Args[c.Args.Count - 2] == "--subscription" && c.Args[c.Args.Count - 1] == "sub-1");
    }

    [Fact]
    public async Task Deploy_SpecPathWithSpaces_IsOneArgument()
    {
        var fake = new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["containerapp", "create"], new ProcessResult(0, "{\"id\":\"/subs/x/apps/api\"}", ""));
        var client = new AcaCliClient(new AcaTargetConfig { ResourceGroup = "my rg", EnvironmentName = "env" },
            NullLogger.Instance, fake);

        var id = await client.DeployAppAsync(@"C:\My Projects\out\api.yaml", "api", Ct);

        id.ShouldBe("/subs/x/apps/api");
        var args = fake.Single("containerapp", "create").Args;
        fake.Calls.ShouldAllBe(c => c.FileName == "az");
        args[args.ToList().IndexOf("--yaml") + 1].ShouldBe(@"C:\My Projects\out\api.yaml");
        args[args.ToList().IndexOf("--resource-group") + 1].ShouldBe("my rg");
    }
}
