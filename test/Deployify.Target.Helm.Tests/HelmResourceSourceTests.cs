using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// <c>deployify dashboard</c> on Helm. Helm labels what it installs <c>app.kubernetes.io/managed-by: Helm</c>,
/// over the chart's <c>deployify</c>; the namespaces (not in the chart) and the pods (Helm leaves pod
/// templates alone) keep Deployify's label.
/// </summary>
public sealed class HelmResourceSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Selector = "app.kubernetes.io/managed-by in (deployify,Helm)";

    private const string Namespaces = """
        { "kind": "Namespace", "metadata": { "name": "test-api", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "api" } } },
        { "kind": "Namespace", "metadata": { "name": "elsewhere", "labels": { "app.kubernetes.io/managed-by": "Helm" } } }
        """;

    /// <summary>The release api's objects, as Helm leaves them, and another team's release in its own namespace.</summary>
    private const string HelmObjects = """
        {
          "kind": "Deployment",
          "metadata": { "name": "api", "namespace": "test-api", "labels": { "app": "api", "app.kubernetes.io/managed-by": "Helm" },
                        "annotations": { "meta.helm.sh/release-name": "api", "meta.helm.sh/release-namespace": "test-api" } },
          "spec": { "replicas": 2, "template": { "spec": { "containers": [ { "name": "api", "image": "registry/api:1.2" } ] } } },
          "status": { "replicas": 2, "readyReplicas": 2, "updatedReplicas": 2, "conditions": [ { "type": "Available", "status": "True" } ] }
        },
        {
          "kind": "Deployment",
          "metadata": { "name": "theirs", "namespace": "elsewhere", "labels": { "app.kubernetes.io/managed-by": "Helm" } },
          "spec": { "replicas": 1 }, "status": {}
        }
        """;

    private const string Pods = """
        { "items": [ {
          "metadata": { "name": "api-5d8f-aaaaa", "namespace": "test-api", "labels": { "app": "api", "app.kubernetes.io/managed-by": "deployify" } },
          "spec": { "containers": [ { "name": "api", "image": "registry/api:1.2" } ] },
          "status": { "phase": "Running", "conditions": [ { "type": "Ready", "status": "True" } ],
                      "containerStatuses": [ { "name": "api", "restartCount": 0, "state": { "running": {} } } ] }
        } ] }
        """;

    /// <summary>A cluster that answers a label selector as Kubernetes does: Helm's objects only to one that takes them in.</summary>
    private static FakeProcessRunner Cluster()
        => new FakeProcessRunner()
            .When(c => c.Args.Contains("namespaces,deployments,services,ingresses,configmaps"), c => new ProcessResult(0,
                "{ \"kind\": \"List\", \"items\": [" + Namespaces + (c.Args.Contains(Selector) ? "," + HelmObjects : "") + "] }", ""))
            .When(["get", "pods", "--all-namespaces", "-l", "app.kubernetes.io/managed-by=deployify"], new ProcessResult(0, Pods, ""));

    private static IResourceSource Source(FakeProcessRunner kubectl)
        => new HelmDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl)
            .CreateResourceSource(Fixtures.Config(), new ResourceSourceOptions { PollInterval = TimeSpan.FromMilliseconds(10) },
                NullLoggerFactory.Instance);

    private static async Task<IReadOnlyList<ResourceSnapshot>> FirstSetAsync(IResourceSource source)
    {
        await foreach (var set in source.WatchAsync(Ct))
        {
            return set;
        }

        throw new InvalidOperationException("The source ended without a set.");
    }

    [Fact]
    public void TheHelmTarget_HasADashboard()
        => new HelmDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, new FakeProcessRunner())
            .ShouldBeAssignableTo<IResourceSourceProvider>();

    [Fact]
    public async Task TheReleasesDeployments_AreShown_WithTheirPods_DespiteHelmsLabel()
    {
        await using var source = Source(Cluster());

        var set = await FirstSetAsync(source);

        // Only the environment's own namespaces: another team's Helm release isn't shown.
        set.Select(r => (r.Name, r.ResourceType, r.Parent)).ShouldBe(
        [
            ("api", "Deployment", null),
            ("api-5d8f-aaaaa", "Pod", "api")
        ]);
        source.DisplayName.ShouldStartWith("Helm (");
    }

    [Fact]
    public async Task Stop_ScalesTheReleasesDeploymentToZero()
    {
        var fake = Cluster();
        await using var source = Source(fake);
        await FirstSetAsync(source);

        var result = await source.ExecuteCommandAsync("api", ResourceCommandNames.Stop, Ct);

        result.Success.ShouldBeTrue(result.Message);
        fake.Calls.ShouldContain(c => c.Args.Contains("scale") && c.Args.Contains("--replicas=0") && c.Args.Contains("test-api"));
    }
}
