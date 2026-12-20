using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary><c>deployify dashboard</c> on OpenShift: Routes are read, and their hosts are the services' URLs.</summary>
public sealed class OpenShiftDashboardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ManagedObjects = """
    {
      "kind": "List",
      "items": [
        { "kind": "Namespace", "metadata": { "name": "shop-api", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "api" } } },
        {
          "kind": "Deployment",
          "metadata": { "name": "api", "namespace": "shop-api" },
          "spec": { "replicas": 1, "template": { "spec": { "containers": [ { "name": "api", "image": "quay.io/shop/api:v1" } ] } } },
          "status": { "replicas": 1, "readyReplicas": 1, "updatedReplicas": 1 }
        },
        {
          "kind": "Service",
          "metadata": { "name": "api", "namespace": "shop-api" },
          "spec": { "ports": [ { "name": "http", "port": 8080 } ] }
        },
        {
          "kind": "Route",
          "metadata": { "name": "api", "namespace": "shop-api" },
          "spec": { "host": "api-shop-api.apps.ocp.example.com", "to": { "kind": "Service", "name": "api" }, "tls": { "termination": "edge" } }
        }
      ]
    }
    """;

    [Fact]
    public async Task ARoutesHost_IsTheServicesPublicUrl()
    {
        var kubectl = new FakeProcessRunner()
            .When(["get", "namespaces,deployments,services,ingresses,routes,configmaps"], new ProcessResult(0, ManagedObjects, ""))
            .When(["get", "pods", "--all-namespaces", "-l", "app.kubernetes.io/managed-by=deployify"], new ProcessResult(0, """{ "items": [] }""", ""));
        var target = new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl);

        await using var source = target.CreateResourceSource(
            Fixtures.Config(), new ResourceSourceOptions { PollInterval = TimeSpan.FromMilliseconds(10) }, NullLoggerFactory.Instance);
        IReadOnlyList<ResourceSnapshot>? set = null;
        await foreach (var first in source.WatchAsync(Ct))
        {
            set = first;
            break;
        }

        set!.Single(r => r.Name == "api").Urls.ShouldBe(
        [
            new ResourceUrl(null, "https://api-shop-api.apps.ocp.example.com"),
            new ResourceUrl("http", "http://api.shop-api.svc.cluster.local:8080", IsInternal: true)
        ]);
    }
}
