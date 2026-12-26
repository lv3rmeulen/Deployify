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

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// validate: helm lint, then the rendered objects through kubectl's dry run, as the Kubernetes target
/// checks its files. helm lint alone passes what the API server refuses.
/// </summary>
public sealed class HelmValidateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Rendered = "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: api\n  namespace: test-api\n";

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    /// <summary>A cluster with Deployify's namespaces for the given services; helm template renders <see cref="Rendered"/>.</summary>
    private static FakeProcessRunner Cluster(params string[] namespaces)
        => new FakeProcessRunner()
            .When(c => c.FileName == "helm" && c.Args.Contains("template"), _ => Ok(Rendered))
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                Ok(KubernetesNamespaceList.Of("test", namespaces)));

    private static ValidationResult For(System.Collections.Generic.IReadOnlyList<ValidationResult> results, string service)
        => results.Single(r => r.ArtifactName.Replace('\\', '/').EndsWith("/helm/" + service));

    [Fact]
    public async Task TheRenderedChart_IsDryRunOnTheServer_WhenItsNamespaceExists()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis");
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
        var template = fake.Calls.Single(c => c.FileName == "helm" && c.Args.Contains("template") && c.Args.Contains("api"));
        template.Args.ShouldBe(["template", "api", dir.File("helm", "api"), "--namespace", "test-api"]);
        // On stdin, unlogged: an inline-secret chart renders the Secret's values.
        template.Sensitive.ShouldBeTrue();
        var dryRuns = fake.Calls.Where(c => c.FileName == "kubectl" && c.Args.Contains("--validate=strict")).ToList();
        dryRuns.Count.ShouldBe(results.Count);
        dryRuns.ShouldAllBe(c => c.Args.Contains("--dry-run=server") && c.Args.Contains("-f") && c.Args.Contains("-"));
        dryRuns.ShouldAllBe(c => c.Stdin == Rendered && c.Sensitive);
    }

    [Fact]
    public async Task BeforeAFirstDeploy_TheDryRunIsOnTheClient()
    {
        // The server would refuse every object in a namespace that isn't there yet.
        var fake = Cluster();
        using var dir = new TempDir();

        await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        fake.Calls.Where(c => c.FileName == "kubectl" && c.Args.Contains("--validate=strict"))
            .ShouldAllBe(c => c.Args.Contains("--dry-run=client"));
    }

    [Fact]
    public async Task WhatTheApiServerRefuses_IsAnError_ThoughHelmLintPasses()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis")
            .When(c => c.FileName == "kubectl" && c.Args.Contains("--validate=strict"), _ => new ProcessResult(1, "",
                "The Deployment \"api\" is invalid: spec.template.spec.containers[0].resources.limits.cpu: Invalid value: \"lots\""));
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        For(results, "api").Errors.ShouldHaveSingleItem().ShouldContain("Invalid value: \"lots\"");
    }

    [Fact]
    public async Task AChartHelmLintRejects_IsNotRendered()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis")
            .When(c => c.FileName == "helm" && c.Args.Contains("lint"), _ => new ProcessResult(1, "[ERROR] Chart.yaml: version is required", ""));
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        For(results, "api").Errors.ShouldBe(["[ERROR] Chart.yaml: version is required"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("template"));
    }

    [Fact]
    public async Task AChartHelmCannotRender_IsAnError()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis")
            .When(c => c.FileName == "helm" && c.Args.Contains("template"), _ => new ProcessResult(1, "", "Error: parse error at (api/templates/deployment.yaml:12)"));
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        For(results, "api").Errors.ShouldBe(["helm template failed: Error: parse error at (api/templates/deployment.yaml:12)"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("--validate=strict"));
    }

    [Fact]
    public async Task WithoutKubectl_OnlyHelmLintRuns()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis");
        fake.Missing.Add("kubectl");
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
        fake.Calls.ShouldContain(c => c.FileName == "helm" && c.Args.Contains("lint"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("template"));
    }

    [Fact]
    public async Task WithAnUnreachableCluster_OnlyHelmLintRuns()
    {
        var fake = Cluster()
            .When(["get", "namespaces", "-l", "app.kubernetes.io/managed-by=deployify"],
                new ProcessResult(1, "", "Unable to connect to the server: dial tcp: i/o timeout"));
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
        fake.Calls.ShouldContain(c => c.FileName == "helm" && c.Args.Contains("lint"));
        fake.Calls.ShouldNotContain(c => c.Args.Contains("template"));
    }

    [Fact]
    public async Task WithoutHelm_TheChartsAreOnlyWritten()
    {
        var fake = Cluster("test-api", "test-worker", "test-redis");
        fake.Missing.Add("helm");
        using var dir = new TempDir();

        var results = await Target(fake).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.IsValid);
        dir.Read("helm", "api", "Chart.yaml").ShouldContain("name: api");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("--validate=strict"));
    }
}
