using System;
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

namespace Deployify.Target.Compose.Tests;

/// <summary>What destroy and prune do on Compose: the project label is the ownership marker.</summary>
public sealed class ComposeLifecycleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };

    [Fact]
    public async Task ListManaged_IsTheProjectsServices_WithDaprSidecarsFoldedIn()
    {
        var fake = new FakeProcessRunner().When(["ps", "-a", "--filter", "label=com.docker.compose.project=testproject"],
            new ProcessResult(0, "api\napi-dapr\nredis\napi\n", ""));

        var managed = await Target(fake).ListManagedAsync(Fixtures.ComposeConfig(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api", "redis"]);
    }

    [Fact]
    public async Task ListManaged_Throws_WhenDockerIsDown()
    {
        var fake = new FakeProcessRunner().When(["ps", "-a", "--filter", "label=com.docker.compose.project=testproject"],
            new ProcessResult(1, "", "Cannot connect to the Docker daemon"));

        await Should.ThrowAsync<InvalidOperationException>(() => Target(fake).ListManagedAsync(Fixtures.ComposeConfig(), Ct));
    }

    [Fact]
    public async Task Delete_RemovesTheServicesContainers_AndItsSidecar()
    {
        var fake = new FakeProcessRunner()
            .When(spec => spec.Args.Contains("label=com.docker.compose.service=api"), _ => new ProcessResult(0, "c1\n", ""))
            .When(spec => spec.Args.Contains("label=com.docker.compose.service=api-dapr"), _ => new ProcessResult(0, "c2\n", ""))
            .When(["inspect"], new ProcessResult(0, """[{"Id":"c1","Image":"i","State":{"Status":"running","ExitCode":0},"RestartCount":0}]""", ""));

        await Target(fake).DeleteServiceAsync(Fixtures.ComposeConfig(), "api", new DeleteOptions(), Ct);

        fake.Calls.Where(c => c.Args.Count > 0 && c.Args[0] == "rm").ShouldNotBeEmpty();
        fake.Calls.Where(c => c.Args.Count > 0 && c.Args[0] == "rm").ShouldAllBe(c => c.Args.Contains("-f"));
    }

    [Fact]
    public async Task DestroyEnvironment_RemovesTheNetwork_ButKeepsVolumesUnlessAsked()
    {
        var fake = new FakeProcessRunner();

        var removed = await Target(fake).DestroyEnvironmentAsync(Fixtures.ComposeConfig(), new DeleteOptions(), Ct);

        removed.ShouldBe(["network testproject"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("volume"));
    }

    [Fact]
    public async Task DestroyEnvironment_WithVolumes_RemovesTheProjectsVolumes()
    {
        var fake = new FakeProcessRunner().When(["volume", "ls"], new ProcessResult(0, "testproject_pgdata\n", ""));

        var removed = await Target(fake).DestroyEnvironmentAsync(Fixtures.ComposeConfig(), new DeleteOptions { RemoveVolumes = true }, Ct);

        removed.ShouldBe(["network testproject", "volume testproject_pgdata"]);
        fake.Single("volume", "rm").Args.ShouldContain("testproject_pgdata");
    }

    // ── The shared network ────────────────────────────────────────────────────

    private static ComposeRunner Runner(FakeProcessRunner fake)
        => new(new ComposeTargetConfig { ProjectName = "testproject" }, NullLogger.Instance, fake);

    /// <summary>A fake where the project network is missing and the legacy one is absent.</summary>
    private static FakeProcessRunner NoNetworks()
        => new FakeProcessRunner().When(["network", "inspect"], new ProcessResult(1, "", "Error: No such network"));

    /// <summary>Compose's own network from earlier versions, with api (c1) and pg (c2) on it.</summary>
    private static FakeProcessRunner WithLegacyNetwork(FakeProcessRunner fake) => fake
        .When(spec => spec.Args is ["network", "inspect", "--format", var f, "testproject_testproject"] && f.Contains("Labels"),
            _ => new ProcessResult(0, "testproject\n", ""))
        .When(spec => spec.Args is ["network", "inspect", "--format", var f, "testproject_testproject"] && f.Contains("Containers"),
            _ => new ProcessResult(0, "c1\nc2\n", ""))
        .When(spec => spec.Args is ["inspect", "--format", _, "c1"], _ => new ProcessResult(0, "api\n", ""))
        .When(spec => spec.Args is ["inspect", "--format", _, "c2"], _ => new ProcessResult(0, "pg\n", ""));

    [Fact]
    public async Task EnsureNetwork_CreatesTheProjectNetwork()
    {
        var fake = NoNetworks();

        await Runner(fake).EnsureNetworkAsync(Ct);

        fake.Single("network", "create").Args.ShouldBe(["network", "create", "testproject"]);
    }

    [Fact]
    public async Task EnsureNetwork_Throws_WhenTheNetworkCantBeCreated()
    {
        var fake = NoNetworks().When(["network", "create"], new ProcessResult(1, "", "permission denied"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Runner(fake).EnsureNetworkAsync(Ct));

        ex.Message.ShouldContain("permission denied");
    }

    [Fact]
    public async Task EnsureNetwork_ConnectsContainersOnTheLegacyNetwork_UnderTheirServiceNames()
    {
        var fake = WithLegacyNetwork(new FakeProcessRunner());

        await Runner(fake).EnsureNetworkAsync(Ct);

        var connects = fake.Calls.Where(c => c.Args is ["network", "connect", ..]).Select(c => string.Join(' ', c.Args)).ToList();
        connects.ShouldBe([
            "network connect --alias api testproject c1",
            "network connect --alias pg testproject c2"
        ]);
    }

    [Fact]
    public async Task EnsureNetwork_LeavesAnUnrelatedNetworkWithTheLegacyName_Alone()
    {
        var fake = new FakeProcessRunner().When(["network", "inspect", "--format"], new ProcessResult(0, "someoneelse\n", ""));

        await Runner(fake).EnsureNetworkAsync(Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("connect"));
    }

    [Fact]
    public async Task RemoveLegacyNetwork_DisconnectsItsContainers_ThenRemovesIt()
    {
        var fake = WithLegacyNetwork(new FakeProcessRunner());

        (await Runner(fake).RemoveLegacyNetworkAsync(Ct)).ShouldBeTrue();

        fake.Calls.Where(c => c.Args is ["network", "disconnect", ..]).Select(c => c.Args[^1]).ShouldBe(["c1", "c2"]);
        fake.Single("network", "rm").Args.ShouldBe(["network", "rm", "testproject_testproject"]);
    }

    [Fact]
    public async Task DestroyEnvironment_AlsoRemovesTheLegacyNetwork()
    {
        var fake = WithLegacyNetwork(new FakeProcessRunner());

        var removed = await Target(fake).DestroyEnvironmentAsync(Fixtures.ComposeConfig(), new DeleteOptions(), Ct);

        removed.ShouldBe(["network testproject", "network testproject_testproject"]);
    }
}
