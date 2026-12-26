using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// The Helm target needs the helm-diff plugin, 3.3.0 or later, to compare a chart with the cluster.
/// Without it no installed service could be compared, so plan, drift checks and prune would never
/// work: ping, plan and deploying stop at the start, with the command that installs it. Rolling back
/// and removing don't need it, so a failed deploy can always be undone.
/// </summary>
public sealed class HelmDiffPluginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static bool IsPluginCheck(ProcessSpec c) => c.FileName == "helm" && c.Args.SequenceEqual(["diff", "version"]);

    /// <summary>A helm without the plugin, and a cluster with the release api in test-api.</summary>
    private static FakeProcessRunner WithoutThePlugin()
        => new FakeProcessRunner()
            .When(IsPluginCheck, _ => new ProcessResult(1, "", "Error: unknown command \"diff\" for \"helm\""))
            .When(c => c.FileName == "helm" && c.Args.Contains("status"),
                _ => Ok("{\"name\":\"api\",\"namespace\":\"test-api\",\"version\":4,\"info\":{\"status\":\"deployed\"}}"))
            .When(["get", "deployment", "api"],
                Ok("{\"metadata\":{\"name\":\"api\",\"generation\":9},\"spec\":{\"replicas\":1},\"status\":{}}"))
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                Ok(KubernetesNamespaceList.Of("test", "test-api")));

    private static bool Changes(ProcessSpec c)
        => (c.FileName == "helm" && (c.Args.Contains("upgrade") || c.Args.Contains("rollback") || c.Args.Contains("uninstall")))
           || (c.FileName == "kubectl" && (c.Args.Contains("--server-side") || c.Args.Contains("apply") || c.Args.Contains("delete")));

    [Fact]
    public async Task Ping_SaysHowToInstallThePlugin()
    {
        var (ok, error) = await Target(WithoutThePlugin()).PingAsync(Fixtures.Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldContain("helm-diff plugin (3.3.0 or later)");
        error!.ShouldContain("helm plugin install https://github.com/databus23/helm-diff");
    }

    [Fact]
    public async Task Plan_StopsAtTheStart_ForEveryService_AndComparesNothing()
    {
        var fake = WithoutThePlugin();
        using var dir = new TempDir();

        var plan = await Target(fake).PlanAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        plan.UnknownCount.ShouldBe(3);
        plan.Unknown.ShouldAllBe(u => u.Reason.Contains("helm plugin install"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("upgrade") || c.Args.Contains("list"));
    }

    [Fact]
    public async Task Apply_ChangesNothing_AndSaysWhy()
    {
        var fake = WithoutThePlugin();
        using var dir = new TempDir();
        var target = Target(fake);
        await target.GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("helm-diff"));
        fake.Calls.ShouldNotContain(c => Changes(c));
    }

    [Fact]
    public async Task AHealthGatedDeploy_StopsAtTheSnapshot_BeforeAnythingChanges()
    {
        var fake = WithoutThePlugin();

        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).CaptureAsync(Fixtures.Manifest(), Fixtures.Config(), "api", Ct));

        error.Message.ShouldContain("helm plugin install");
        fake.Calls.ShouldNotContain(c => Changes(c));
    }

    [Fact]
    public async Task RollingBack_DoesntNeedThePlugin()
    {
        var fake = WithoutThePlugin();
        var snapshot = new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = "3", Data = { ["namespace"] = "test-api" } };

        (await Target(fake).RestoreAsync(Fixtures.Config(), snapshot, Ct)).ShouldBe("9");

        fake.Single("rollback", "api", "3");
        fake.Calls.ShouldNotContain(c => IsPluginCheck(c));
    }

    [Fact]
    public async Task Removing_DoesntNeedThePlugin()
    {
        var fake = WithoutThePlugin();

        await Target(fake).DeleteServiceAsync(Fixtures.Config(), "api", new DeleteOptions(), Ct);

        fake.Single("uninstall", "api");
        fake.Calls.ShouldNotContain(c => IsPluginCheck(c));
    }

    [Theory]
    [InlineData("3.2.1", "this is 3.2.1")]
    [InlineData("3.3.0", null)]
    [InlineData("v3.15.16\n", null)]
    [InlineData("", null)] // a version this can't read: helm diff itself says so if it's too old
    public async Task APluginOlderThan330_IsTooOld(string printed, string? problem)
    {
        var fake = new FakeProcessRunner().When(IsPluginCheck, _ => Ok(printed));

        var found = await HelmRunner.DiffPluginProblemAsync(fake, Ct);

        if (problem is null)
        {
            found.ShouldBeNull();
        }
        else
        {
            found!.ShouldContain(problem);
            found!.ShouldContain("helm plugin update diff");
        }
    }
}
