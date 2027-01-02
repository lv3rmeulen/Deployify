using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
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

public sealed class ComposeRolloutTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Old = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string New = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private static ComposeDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = fake };

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static ComposeContainerStatus Container(string image, string status = "running", string? health = null,
        int restarts = 0, int exitCode = 0)
        => new("c1", image, status, health, restarts, exitCode, null);

    private static string Inspect(string image, string? configFiles = null, string status = "running", string[]? env = null)
    {
        var labels = new JsonObject { ["com.docker.compose.service"] = "api" };
        if (configFiles is not null)
        {
            labels["com.docker.compose.project.config_files"] = configFiles;
        }

        return new JsonArray(new JsonObject
        {
            ["Id"] = "c1",
            ["Image"] = image,
            ["RestartCount"] = 0,
            ["State"] = new JsonObject { ["Status"] = status, ["ExitCode"] = 0 },
            ["Config"] = new JsonObject
            {
                ["Labels"] = labels,
                ["Env"] = env is null ? null : new JsonArray([.. env.Select(e => (JsonNode?)JsonValue.Create(e))])
            }
        }).ToJsonString();
    }

    // ── Health evaluation ────────────────────────────────────────────────────

    [Fact]
    public void Running_WithoutHealthcheck_IsHealthy()
    {
        var obs = ComposeRolloutHealth.Evaluate([Container(New)], New);

        obs.State.ShouldBe(HealthState.Healthy);
        obs.Detail.ShouldBe("1 container(s) running (no healthcheck)");
    }

    [Fact]
    public void HealthcheckStarting_IsProgressing_ThenHealthy()
    {
        ComposeRolloutHealth.Evaluate([Container(New, health: "starting")], New).State.ShouldBe(HealthState.Progressing);
        ComposeRolloutHealth.Evaluate([Container(New, health: "healthy")], New).State.ShouldBe(HealthState.Healthy);
    }

    [Theory]
    [InlineData("exited", null, 0)]
    [InlineData("running", "unhealthy", 0)]
    [InlineData("restarting", null, 3)]
    public void CrashedOrUnhealthy_IsFailed(string status, string? health, int restarts)
        => ComposeRolloutHealth.Evaluate([Container(New, status, health, restarts, exitCode: 1)], New)
            .State.ShouldBe(HealthState.Failed);

    [Fact]
    public void OtherImage_IsFailed()
        => ComposeRolloutHealth.Evaluate([Container(Old)], New).State.ShouldBe(HealthState.Failed);

    [Fact]
    public void OldContainerStillRunning_IsProgressing()
        => ComposeRolloutHealth.Evaluate([Container(New), Container(Old)], New).State.ShouldBe(HealthState.Progressing);

    [Fact]
    public void InspectOutputIsParsed()
    {
        var c = ComposeContainerStatus.ParseInspect(Inspect(New, "/app/compose.yml")).Single();

        c.ImageId.ShouldBe(New);
        c.Status.ShouldBe("running");
        c.ConfigFiles.ShouldBe("/app/compose.yml");
    }

    // ── Capture / restore through docker ─────────────────────────────────────

    [Fact]
    public async Task Capture_RecordsImageIdAndComposeFiles()
    {
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(Old, "/app/compose.yml")));

        var snap = await Target(fake).CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);

        snap.Existed.ShouldBeTrue();
        snap.Revision.ShouldBe(Old);
        snap.Data["configFiles"].ShouldBe("/app/compose.yml");
        fake.Single("ps", "-a", "-q").Args.ShouldContain("label=com.docker.compose.project=testproject");
    }

    [Fact]
    public async Task Capture_NoContainers_IsNew()
    {
        var fake = new FakeProcessRunner().When(["ps", "-a", "-q"], Ok(""));

        var snap = await Target(fake).CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);

        snap.Existed.ShouldBeFalse();
    }

    [Fact]
    public async Task Restore_PinsThePreviousImage_ThroughAnOverrideFile()
    {
        using var dir = new TempDir();
        var composeFile = Path.Combine(dir.Path, "compose.yml");
        await File.WriteAllTextAsync(composeFile, "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New, composeFile)));
        var snapshot = new ServiceSnapshot
        {
            ServiceName = "api", Existed = true, Revision = Old, Data = new() { ["configFiles"] = composeFile }
        };

        var waitFor = await Target(fake).RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct);

        waitFor.ShouldBe(Old);
        var overridePath = Path.Combine(dir.Path, "rollback.api.override.yml");
        var pinned = await File.ReadAllTextAsync(overridePath, Ct);
        pinned.ShouldContain($"image: \"{Old}\"");
        pinned.ShouldContain("pull_policy: never");
        var up = fake.Single("up", "-d", "--no-deps", "api").Args.ToList();
        up[up.IndexOf("-f") + 1].ShouldBe(composeFile);
        up[up.LastIndexOf("-f") + 1].ShouldBe(overridePath);
    }

    [Fact]
    public async Task CaptureThenRestore_BringsTheOldEnvironmentBack()
    {
        using var dir = new TempDir();
        var composeFile = Path.Combine(dir.Path, "compose.yml");
        await File.WriteAllTextAsync(composeFile, "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(Old, composeFile, env: ["MODE=old", "PRICE=$5", "EMPTY="])));
        var target = Target(fake);

        var snap = await target.CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);
        fake.When(["inspect", "c1"], Ok(Inspect(New, composeFile, env: ["MODE=new"])));
        await target.RestoreAsync(Fixtures.ComposeConfig(), snap, Ct);

        File.Exists(snap.Data["envBackup"]).ShouldBeTrue();
        Path.GetDirectoryName(snap.Data["envBackup"]).ShouldBe(Path.Combine(dir.Path, ".deployify-rollback"));
        var pinned = await File.ReadAllTextAsync(Path.Combine(dir.Path, "rollback.api.override.yml"), Ct);
        pinned.ShouldContain("environment: !override");
        pinned.ShouldContain("\"MODE\": \"old\"");
        pinned.ShouldContain("\"PRICE\": \"$$5\"");   // not interpolated by Compose
        pinned.ShouldContain("\"EMPTY\": \"\"");
        pinned.ShouldNotContain("new");
    }

    [Fact]
    public async Task Restore_UnchangedImage_DoesNothing()
    {
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(Old)));

        var waitFor = await Target(fake).RestoreAsync(Fixtures.ComposeConfig(),
            new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = Old }, Ct);

        waitFor.ShouldBe(Old);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("up"));
    }

    /// <summary>A sidecar shares the network namespace of the container it started with: it must be replaced with its app (#13).</summary>
    [Fact]
    public async Task ApplyService_RecreatesTheDaprSidecar_AfterItsApp()
    {
        using var dir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "compose.yml"), "services: {}", Ct);
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New)));

        var applied = await Target(fake).ApplyServiceAsync(manifest, Fixtures.ComposeConfig(), dir.Path, "api", Ct);

        applied.Success.ShouldBeTrue();
        var ups = fake.Calls.Where(c => c.Args.Contains("up")).Select(c => string.Join(' ', c.Args.SkipWhile(a => a != "up"))).ToList();
        ups.ShouldBe(["up -d --no-deps api", "up -d --no-deps --force-recreate api-dapr"]);
    }

    [Fact]
    public async Task ApplyService_WithoutDapr_LeavesSidecarsAlone()
    {
        using var dir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "compose.yml"), "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New)));

        await Target(fake).ApplyServiceAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), dir.Path, "api", Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("api-dapr"));
    }

    [Fact]
    public async Task Restore_RecreatesTheDaprSidecar_WhenTheServiceHasOne()
    {
        using var dir = new TempDir();
        var composeFile = Path.Combine(dir.Path, "compose.yml");
        await File.WriteAllTextAsync(composeFile, "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New, composeFile)));

        await Target(fake).RestoreAsync(Fixtures.ComposeConfig(),
            new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = Old, Data = new() { ["configFiles"] = composeFile } }, Ct);

        fake.Single("--force-recreate", "api-dapr").Args.ShouldContain(Path.Combine(dir.Path, "rollback.api.override.yml"));
    }

    /// <summary>A rollout that changed only config or secrets keeps the image: the environment must still come back (#12).</summary>
    [Fact]
    public async Task Restore_SameImage_NewEnvironment_BringsTheOldEnvironmentBack()
    {
        using var dir = new TempDir();
        var composeFile = Path.Combine(dir.Path, "compose.yml");
        await File.WriteAllTextAsync(composeFile, "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(Old, composeFile, env: ["DB=good"])));
        var target = Target(fake);

        var snap = await target.CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);
        fake.When(["inspect", "c1"], Ok(Inspect(Old, composeFile, env: ["DB=broken"])));
        var waitFor = await target.RestoreAsync(Fixtures.ComposeConfig(), snap, Ct);

        waitFor.ShouldBe(Old);
        fake.Single("up", "-d", "--no-deps", "api").ShouldNotBeNull();
        var pinned = await File.ReadAllTextAsync(Path.Combine(dir.Path, "rollback.api.override.yml"), Ct);
        pinned.ShouldContain("\"DB\": \"good\"");
    }

    [Fact]
    public async Task Restore_SameImage_SameEnvironment_DoesNothing()
    {
        using var dir = new TempDir();
        var composeFile = Path.Combine(dir.Path, "compose.yml");
        await File.WriteAllTextAsync(composeFile, "services: {}", Ct);
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(Old, composeFile, env: ["A=1", "B=2"])));
        var target = Target(fake);

        var snap = await target.CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);
        fake.When(["inspect", "c1"], Ok(Inspect(Old, composeFile, env: ["B=2", "A=1"])));
        await target.RestoreAsync(Fixtures.ComposeConfig(), snap, Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("up"));
    }

    [Fact]
    public async Task Restore_NewService_RemovesItsContainers()
    {
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New)));

        var waitFor = await Target(fake).RestoreAsync(Fixtures.ComposeConfig(),
            new ServiceSnapshot { ServiceName = "api", Existed = false }, Ct);

        waitFor.ShouldBeNull();
        fake.Single("rm", "-f").Args.ShouldContain("c1");
    }

    [Fact]
    public async Task Restore_WithoutTheOriginalComposeFile_Throws()
    {
        var fake = new FakeProcessRunner()
            .When(["ps", "-a", "-q"], Ok("c1\n"))
            .When(["inspect", "c1"], Ok(Inspect(New)));

        await Should.ThrowAsync<System.InvalidOperationException>(() => Target(fake).RestoreAsync(Fixtures.ComposeConfig(),
            new ServiceSnapshot { ServiceName = "api", Existed = true, Revision = Old }, Ct));
    }
}
