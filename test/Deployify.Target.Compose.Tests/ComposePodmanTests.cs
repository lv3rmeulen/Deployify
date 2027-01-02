using System;
using System.Collections.Generic;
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

namespace Deployify.Target.Compose.Tests;

/// <summary>Compose with Podman (#56): what differs from Docker was found with Podman 5.4.0 and Docker Compose 5.8.1.</summary>
public sealed class ComposePodmanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeProcessRunner Podman(string version = "5.4.0", string compose = "Docker Compose version v5.8.1\n")
        => new FakeProcessRunner { Missing = { "docker", "docker-compose" } }
            .When(["--version"], new ProcessResult(0, $"podman version {version}\n", ""))
            .When(["compose", "version"], new ProcessResult(0, compose, ""));

    private static ComposeRunner Runner(FakeProcessRunner fake)
        => new(new ComposeTargetConfig { ProjectName = "shop" }, NullLogger.Instance, fake, ContainerRuntime.Podman);

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };

    private static EnvironmentConfig Config()
    {
        var config = Fixtures.ComposeConfig("shop");
        config.ContainerRuntime = ContainerRuntime.Podman;
        return config;
    }

    [Fact]
    public async Task PodmanCompose_IsFound_WithBothVersions()
    {
        var (cli, problem) = await ComposeRunner.FindCliAsync(Podman(), ContainerRuntime.Podman, Ct);

        problem.ShouldBeNull();
        (cli!.FileName, cli.Version, cli.PodmanVersion).ShouldBe(("podman", new Version(5, 8, 1), new Version(5, 4, 0)));
        cli.Warnings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOldPodman_SaysWhatHappens()
        => (await ComposeRunner.FindCliAsync(Podman("4.9.3"), ContainerRuntime.Podman, Ct)).Cli!.Warnings()
            .ShouldHaveSingleItem().ShouldContain("Update Podman to 5.4.0 or later");

    /// <summary>It would pass for Docker Compose v1 by its version, 1.0.6.</summary>
    [Fact]
    public async Task PodmanComposeThePythonTool_IsRefused()
    {
        var (cli, problem) = await ComposeRunner.FindCliAsync(
            Podman(compose: "podman-compose version 1.0.6\npodman version 5.4.0\n"), ContainerRuntime.Podman, Ct);

        cli.ShouldBeNull();
        problem!.ShouldContain("Install Docker Compose");
    }

    [Fact]
    public async Task WithoutDocker_PodmanIsNamed_ButNotUsed()
    {
        var (cli, problem) = await ComposeRunner.FindCliAsync(Podman(), ContainerRuntime.Docker, Ct);

        cli.ShouldBeNull();
        problem!.ShouldContain("set containerRuntime to Podman");
    }

    [Fact]
    public async Task WithoutPodman_PingSaysSo()
    {
        var (ok, error) = await Target(new FakeProcessRunner { Missing = { "podman" } }).PingAsync(Config(), Ct);

        ok.ShouldBeFalse();
        error.ShouldBe("ContainerRuntime is Podman, but 'podman' is not installed.");
    }

    /// <summary><c>podman</c> works without its API, and Docker Compose doesn't.</summary>
    [Fact]
    public async Task WithoutPodmansApi_PingSaysHowToStartIt()
    {
        var fake = Podman().When(["compose", "ls"], new ProcessResult(1, "", "failed to connect to the docker API"));

        var (ok, error) = await Target(fake).PingAsync(Config(), Ct);

        ok.ShouldBeFalse();
        error!.ShouldContain("podman.socket");
    }

    [Fact]
    public async Task EveryCommand_RunsPodman_AndComposeTalksToTheSameEngine()
    {
        var fake = Podman();
        var runner = Runner(fake);

        await runner.EnsureNetworkAsync(Ct);
        await runner.UpAsync("compose.yml", ct: Ct);
        await runner.GetProjectServicesAsync(Ct);
        await runner.RemoveProjectResourcesAsync(removeVolumes: true, Ct);

        fake.Calls.ShouldAllBe(c => c.FileName == "podman");
        fake.Single("compose", "-p", "shop", "-f", "compose.yml", "up").Env.ShouldBe(
            new Dictionary<string, string?> { ["PODMAN_COMPOSE_WARNING_LOGS"] = "false", ["DOCKER_HOST"] = null }, ignoreOrder: true);
        fake.Calls.SelectMany(c => c.Args).ShouldNotContain(a => a.Contains("{{.Label "), "Podman has no .Label");
        fake.Calls.SelectMany(c => c.Args).ShouldNotContain("shop_shop", "only versions that ran Docker used that network");
    }

    [Theory]
    [InlineData(ContainerRuntime.Podman, null, null)]
    [InlineData(ContainerRuntime.Podman, 5, "5")]
    [InlineData(ContainerRuntime.Docker, null, "all")]
    public async Task Logs_AskForATail_TheRuntimeUnderstands(ContainerRuntime runtime, int? tail, string? expected)
    {
        var fake = new FakeProcessRunner();
        var runner = new ComposeRunner(new ComposeTargetConfig(), NullLogger.Instance, fake, runtime);

        await foreach (var _ in runner.StreamContainerLogsAsync("abc", tail, since: null, follow: false, Ct))
        {
        }

        var args = fake.Calls.ShouldHaveSingleItem().Args.ToList();
        (args.IndexOf("--tail") is >= 0 and var at ? args[at + 1] : null).ShouldBe(expected);
    }

    /// <summary>As Docker gives them: the image's ID with its algorithm, and only the environment the service was given.</summary>
    [Fact]
    public void Inspect_ReadsPodmansContainers()
    {
        var image = new string('a', 64);
        var id = "51bd35395d18" + new string('0', 52);

        var status = ComposeContainerStatus.ParseInspect($$"""
            [ { "Id": "{{id}}", "Image": "{{image}}", "RestartCount": 0, "State": { "Status": "running", "ExitCode": 0 },
                "Config": { "Env": [ "container=podman", "A=1", "HOSTNAME=51bd35395d18" ] } } ]
            """).ShouldHaveSingleItem();

        status.ImageId.ShouldBe("sha256:" + image);
        status.Env.ShouldBe(["A=1"]);
    }

    [Fact]
    public void AHostNameTheServiceSets_IsKept()
        => ComposeContainerStatus.ParseInspect("""
            [ { "Id": "51bd35395d180000", "Image": "sha256:a", "State": { "Status": "running" }, "Config": { "Env": [ "HOSTNAME=0.0.0.0" ] } } ]
            """)[0].Env.ShouldBe(["HOSTNAME=0.0.0.0"]);
}
