using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Deployify.Integration.Tests;

public sealed class DashboardIntegrationTests
{
    private static RootCommand Root() => CommandRunner.BuildFull();

    // ── Plan with dashboard disabled (default) ─────────────────────────────────

    [Fact]
    public async Task Plan_NoDashboard_ByDefault()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var outputDir = Path.Combine(dir.Path, "deployify-output");
        var files = Directory.GetFiles(outputDir, "*.nomad.json").Select(Path.GetFileName);
        files.ShouldNotContain("aspire-dashboard.nomad.json");
    }

    // ── Plan with dashboard enabled ────────────────────────────────────────────

    [Fact]
    public async Task Plan_WritesDashboardJob_WhenEnabled()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var outputDir = Path.Combine(dir.Path, "deployify-output");
        File.Exists(Path.Combine(outputDir, "aspire-dashboard.nomad.json")).ShouldBeTrue();
    }

    [Fact]
    public async Task Plan_DashboardJob_ContainsDashboardImage()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var job = await File.ReadAllTextAsync(
            Path.Combine(dir.Path, "deployify-output", "aspire-dashboard.nomad.json"), TestContext.Current.CancellationToken);
        job.ShouldContain("mcr.microsoft.com/dotnet/aspire-dashboard");
    }

    [Fact]
    public async Task Plan_DashboardJob_ContainsOtlpEnvVar()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var job = await File.ReadAllTextAsync(
            Path.Combine(dir.Path, "deployify-output", "aspire-dashboard.nomad.json"), TestContext.Current.CancellationToken);
        job.ShouldContain("ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL");
    }

    [Fact]
    public async Task Plan_WithDashboard_ProducesOriginalServicesPlus1()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var outputDir = Path.Combine(dir.Path, "deployify-output");
        Directory.GetFiles(outputDir, "*.nomad.json").Length.ShouldBe(4); // 3 services + dashboard
    }

    // ── Generate with dashboard ────────────────────────────────────────────────

    [Fact]
    public async Task Generate_WritesDashboardArtifact_WhenEnabled()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        var code = await Root().InvokeAsync(["generate", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        code.ShouldBe(0);
        var outputDir = Path.Combine(dir.Path, "deployify-output");
        File.Exists(Path.Combine(outputDir, "aspire-dashboard.nomad.json")).ShouldBeTrue();
    }

    // ── Compose target with dashboard ──────────────────────────────────────────

    [Fact]
    public async Task Plan_Compose_DashboardServicePresent_WhenEnabled()
    {
        using var dir = new TempDir();
        await Harness.WriteComposeStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var composePath = Path.Combine(dir.Path, "deployify-output", "compose.yml");
        File.Exists(composePath).ShouldBeTrue();
        var yml = await File.ReadAllTextAsync(composePath, TestContext.Current.CancellationToken);
        yml.ShouldContain("aspire-dashboard");
        yml.ShouldContain("mcr.microsoft.com/dotnet/aspire-dashboard");
    }

    [Fact]
    public async Task Plan_Compose_SendsTelemetryToTheDashboard_OverTheProjectNetwork()
    {
        using var dir = new TempDir();
        await Harness.WriteComposeStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var yml = await File.ReadAllTextAsync(
            Path.Combine(dir.Path, "deployify-output", "compose.yml"), TestContext.Current.CancellationToken);
        yml.ShouldContain("http://aspire-dashboard:18889");
        yml.ShouldContain("18888:18888/tcp");
        yml.ShouldNotContain("18889:18889", customMessage: "the OTLP port has no authentication, so it stays off the host");
    }

    [Fact]
    public async Task Plan_NomadConsul_SendsTelemetryThroughTheMesh()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadConsulStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var job = await File.ReadAllTextAsync(
            Path.Combine(dir.Path, "deployify-output", "api.nomad.json"), TestContext.Current.CancellationToken);
        job.ShouldContain("\"OTEL_EXPORTER_OTLP_ENDPOINT\": \"http://localhost:15");
    }

    [Fact]
    public async Task Plan_Nomad_LeavesServicesIndependentOfTheDashboard()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var job = await File.ReadAllTextAsync(
            Path.Combine(dir.Path, "deployify-output", "api.nomad.json"), TestContext.Current.CancellationToken);
        job.ShouldNotContain("OTEL_EXPORTER_OTLP_ENDPOINT", customMessage: "a task waits for the services its environment refers to");
    }

    // ── NomadConsul target with dashboard ──────────────────────────────────────

    [Fact]
    public async Task Plan_NomadConsul_WritesDashboardJob_WhenEnabled()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadConsulStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        await Root().InvokeAsync(["plan", "--project-path", dir.Path], TestContext.Current.CancellationToken);

        var outputDir = Path.Combine(dir.Path, "deployify-output");
        File.Exists(Path.Combine(outputDir, "aspire-dashboard.nomad.json")).ShouldBeTrue();
    }

    // ── Init with --deploy-dashboard ──────────────────────────────────────────

    [Fact]
    public async Task Init_PersistsDeployDashboard_WhenFlagSet()
    {
        using var dir = new TempDir();
        await Root().InvokeAsync([
            "init", "--project-path", dir.Path, "--non-interactive",
            "--target", "Nomad", "--deploy-dashboard"
        ], TestContext.Current.CancellationToken);

        var json = await File.ReadAllTextAsync(Path.Combine(dir.Path, "deployify-state.json"), TestContext.Current.CancellationToken);
        json.ShouldContain("deployDashboard");
    }

    [Fact]
    public async Task Init_DashboardToken_PersistedInStateFile()
    {
        using var dir = new TempDir();
        await Root().InvokeAsync([
            "init", "--project-path", dir.Path, "--non-interactive",
            "--target", "Nomad", "--deploy-dashboard", "--dashboard-token", "env:MY_TOKEN"
        ], TestContext.Current.CancellationToken);

        var json = await File.ReadAllTextAsync(Path.Combine(dir.Path, "deployify-state.json"), TestContext.Current.CancellationToken);
        json.ShouldContain("env:MY_TOKEN");
    }

    // ── CI pipeline with dashboard ─────────────────────────────────────────────

    [Fact]
    public async Task Ci_SkipApply_WithDashboard_ReturnsZero()
    {
        using var dir = new TempDir();
        await Harness.WriteNomadStateAsync(dir.Path, deployDashboard: true, ct: TestContext.Current.CancellationToken);
        await Harness.WriteManifestAsync(dir.Path, ct: TestContext.Current.CancellationToken);

        var code = await Root().InvokeAsync([
            "ci", "--project-path", dir.Path, "--skip-validate", "--skip-apply"
        ], TestContext.Current.CancellationToken);

        code.ShouldBe(0);
    }
}
