using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>What <c>deployify dashboard</c> shows for a Kubernetes environment, and what its commands run.</summary>
public sealed class KubernetesResourceSourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ResourceSourceOptions Options = new() { PollInterval = TimeSpan.FromMilliseconds(10) };

    /// <summary>Two services under prefix "shop", the parameters namespace, and someone else's namespace.</summary>
    private const string ManagedObjects = """
    {
      "kind": "List",
      "items": [
        { "kind": "Namespace", "metadata": { "name": "shop-api", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "api" } } },
        { "kind": "Namespace", "metadata": { "name": "shop-worker", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "worker" } } },
        { "kind": "Namespace", "metadata": { "name": "shop-system" } },
        { "kind": "Namespace", "metadata": { "name": "other-api", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "api" } } },
        {
          "kind": "Deployment",
          "metadata": {
            "name": "api", "namespace": "shop-api", "creationTimestamp": "2026-11-01T10:00:00Z",
            "annotations": { "deployment.kubernetes.io/revision": "4" }
          },
          "spec": {
            "replicas": 2,
            "template": { "spec": { "containers": [ {
              "name": "api", "image": "registry/api:1.2",
              "envFrom": [ { "configMapRef": { "name": "api-config" } }, { "secretRef": { "name": "api-secrets" } } ],
              "env": [
                { "name": "EXTRA", "value": "1" },
                { "name": "DB_PASSWORD", "valueFrom": { "secretKeyRef": { "name": "api-secrets", "key": "DB_PASSWORD" } } }
              ]
            } ] } }
          },
          "status": {
            "replicas": 2, "readyReplicas": 2, "updatedReplicas": 2,
            "conditions": [ { "type": "Available", "status": "True" } ]
          }
        },
        {
          "kind": "Deployment",
          "metadata": { "name": "worker", "namespace": "shop-worker", "annotations": { "deployify/stopped-replicas": "3" } },
          "spec": { "replicas": 0, "template": { "spec": { "containers": [ { "name": "worker", "image": "registry/worker:1" } ] } } },
          "status": {}
        },
        {
          "kind": "Deployment",
          "metadata": { "name": "api", "namespace": "other-api" },
          "spec": { "replicas": 1 }, "status": {}
        },
        {
          "kind": "ConfigMap",
          "metadata": { "name": "api-config", "namespace": "shop-api" },
          "data": { "ASPNETCORE_URLS": "http://+:8080", "EXTRA": "overridden" }
        },
        {
          "kind": "Service",
          "metadata": { "name": "api", "namespace": "shop-api" },
          "spec": { "ports": [ { "name": "http", "port": 8080 } ] }
        },
        {
          "kind": "Ingress",
          "metadata": { "name": "api", "namespace": "shop-api" },
          "spec": {
            "tls": [ { "hosts": [ "api.example.com" ] } ],
            "rules": [ { "host": "api.example.com", "http": { "paths": [ { "path": "/", "backend": { "service": { "name": "api" } } } ] } } ]
          }
        }
      ]
    }
    """;

    private const string Pods = """
    {
      "items": [
        {
          "metadata": { "name": "api-5d8f-aaaaa", "namespace": "shop-api", "labels": { "app": "api" } },
          "spec": { "nodeName": "node-1", "containers": [ { "name": "api", "image": "registry/api:1.2" } ] },
          "status": {
            "phase": "Running", "startTime": "2026-11-01T10:01:00Z", "podIP": "10.0.0.5",
            "conditions": [ { "type": "Ready", "status": "True" } ],
            "containerStatuses": [ { "name": "api", "restartCount": 0, "state": { "running": {} } } ]
          }
        },
        {
          "metadata": { "name": "api-5d8f-bbbbb", "namespace": "shop-api", "labels": { "app": "api" } },
          "spec": { "containers": [ { "name": "api", "image": "registry/api:1.2" } ] },
          "status": {
            "phase": "Running",
            "conditions": [ { "type": "Ready", "status": "False", "message": "containers not ready" } ],
            "containerStatuses": [ { "name": "api", "restartCount": 7, "state": { "waiting": { "reason": "CrashLoopBackOff" } } } ]
          }
        },
        {
          "metadata": { "name": "api-1234-ccccc", "namespace": "other-api", "labels": { "app": "api" } },
          "spec": {}, "status": { "phase": "Running" }
        }
      ]
    }
    """;

    private static FakeProcessRunner Cluster(string managed = ManagedObjects, string pods = Pods)
        => new FakeProcessRunner()
            .When(["get", "namespaces,deployments,services,ingresses,configmaps"], new ProcessResult(0, managed, ""))
            .When(["get", "pods", "--all-namespaces", "-l", "app.kubernetes.io/managed-by=deployify"], new ProcessResult(0, pods, ""));

    private static IResourceSource Source(FakeProcessRunner kubectl, string context = "prod")
    {
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
        {
            Processes = kubectl
        };
        var config = new EnvironmentConfig
        {
            Target = DeploymentTargetType.Kubernetes,
            TargetConfig = new Dictionary<string, object?>
            {
                ["kubernetes"] = JsonSerializer.SerializeToElement(new { namespacePrefix = "shop", context })
            }
        };
        return target.CreateResourceSource(config, Options, NullLoggerFactory.Instance);
    }

    private static async Task<IReadOnlyList<ResourceSnapshot>> FirstSetAsync(IResourceSource source)
    {
        await foreach (var set in source.WatchAsync(Ct))
        {
            return set;
        }

        throw new InvalidOperationException("The source ended without a set.");
    }

    [Fact]
    public async Task Resources_AreTheDeploymentsUnderThePrefix_WithTheirPodsNested()
    {
        await using var source = Source(Cluster());

        var set = await FirstSetAsync(source);

        set.Select(r => (r.Name, r.ResourceType, r.Parent)).ShouldBe(
        [
            ("api", "Deployment", null),
            ("api-5d8f-aaaaa", "Pod", "api"),
            ("api-5d8f-bbbbb", "Pod", "api"),
            ("worker", "Deployment", null)
        ]);
    }

    [Fact]
    public async Task Pods_AreListedByDeployifysLabel_NotEveryPodWithAnAppLabel()
    {
        var fake = Cluster();
        await using var source = Source(fake);

        await FirstSetAsync(source);

        var pods = fake.Calls.Where(c => c.Args.Contains("pods")).ToList();
        pods.ShouldNotBeEmpty();
        pods.ShouldAllBe(c => c.Args.Contains("app.kubernetes.io/managed-by=deployify") && !c.Args.Contains("app"));
    }

    [Fact]
    public async Task ADeployment_WithACrashingPod_IsUnhealthy_AndShowsItsAddressesAndEnvironment()
    {
        await using var source = Source(Cluster());

        var api = (await FirstSetAsync(source)).Single(r => r.Name == "api");

        api.State.ShouldBe(ResourceStates.RuntimeUnhealthy);
        api.StateStyle.ShouldBe(ResourceStateStyle.Warning);
        api.CreatedAt.ShouldBe(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
        api.Urls.ShouldBe(
        [
            new ResourceUrl(null, "https://api.example.com"),
            new ResourceUrl("http", "http://api.shop-api.svc.cluster.local:8080", IsInternal: true)
        ]);

        // envFrom ConfigMap, then env (which wins); secret values are never read.
        api.Environment.ShouldBe(
        [
            new ResourceEnvironmentVariable("ASPNETCORE_URLS", "http://+:8080"),
            new ResourceEnvironmentVariable("DB_PASSWORD", null),
            new ResourceEnvironmentVariable("EXTRA", "1")
        ]);
        api.Properties.Single(p => p.Name == "kubernetes.secrets").Value.ShouldBe("api-secrets");
        api.Properties.Single(p => p.Name == ResourcePropertyNames.ContainerImage).Value.ShouldBe("registry/api:1.2");
        api.Properties.Single(p => p.Name == "kubernetes.revision").Value.ShouldBe("4");
        api.Commands.Select(c => (c.Name, c.Enabled)).ShouldBe([("start", false), ("stop", true), ("restart", true)]);
    }

    [Fact]
    public async Task Pods_ShowTheirOwnState()
    {
        await using var source = Source(Cluster());
        var set = await FirstSetAsync(source);

        var healthy = set.Single(r => r.Name == "api-5d8f-aaaaa");
        healthy.State.ShouldBe(ResourceStates.Running);
        healthy.StateStyle.ShouldBe(ResourceStateStyle.Success);
        healthy.StartedAt.ShouldBe(new DateTimeOffset(2026, 11, 1, 10, 1, 0, TimeSpan.Zero));
        healthy.Properties.Single(p => p.Name == "kubernetes.node").Value.ShouldBe("node-1");

        var crashing = set.Single(r => r.Name == "api-5d8f-bbbbb");
        crashing.State.ShouldBe("CrashLoopBackOff");
        crashing.StateStyle.ShouldBe(ResourceStateStyle.Error);
        crashing.HealthReports.Single().Status.ShouldBe(ResourceHealthStatus.Unhealthy);
        crashing.Properties.Single(p => p.Name == "kubernetes.restarts").Value.ShouldBe("7");
    }

    [Fact]
    public async Task AScaledDownDeployment_IsExited_AndCanBeStarted()
    {
        await using var source = Source(Cluster());

        var worker = (await FirstSetAsync(source)).Single(r => r.Name == "worker");

        worker.State.ShouldBe(ResourceStates.Exited);
        worker.HealthReports.ShouldBeEmpty();
        worker.Commands.Select(c => (c.Name, c.Enabled)).ShouldBe([("start", true), ("stop", false), ("restart", false)]);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Succeeded")]
    public async Task AFinishedPodLeftBehind_IsShown_ButDoesNotCountForItsDeployment(string phase)
    {
        // Kubernetes keeps an evicted pod until it cleans up, also after scaling to 0.
        var pods = $$"""
        { "items": [
          { "metadata": { "name": "api-good", "namespace": "shop-api", "labels": { "app": "api" } }, "spec": {},
            "status": { "phase": "Running", "conditions": [ { "type": "Ready", "status": "True" } ] } },
          { "metadata": { "name": "api-left", "namespace": "shop-api", "labels": { "app": "api" } }, "spec": {},
            "status": { "phase": "{{phase}}", "containerStatuses": [ { "state": { "terminated": { "reason": "Error" } } } ] } },
          { "metadata": { "name": "worker-left", "namespace": "shop-worker", "labels": { "app": "worker" } }, "spec": {},
            "status": { "phase": "{{phase}}", "containerStatuses": [ { "state": { "terminated": { "reason": "Error" } } } ] } }
        ] }
        """;
        await using var source = Source(Cluster(pods: pods));

        var set = await FirstSetAsync(source);

        set.Single(r => r.Name == "api").State.ShouldBe(ResourceStates.Running);
        set.Single(r => r.Name == "worker").State.ShouldBe(ResourceStates.Exited);
        set.Single(r => r.Name == "api-left").Parent.ShouldBe("api");
        set.Single(r => r.Name == "worker-left").Parent.ShouldBe("worker");
    }

    [Fact]
    public async Task ACanarysPods_BelongToTheCanary_NotToTheServiceNextToIt()
    {
        // As CandidateManifests makes them: the canary keeps the service's app label and adds deployify/track.
        const string managed = """
        { "items": [
          { "kind": "Namespace", "metadata": { "name": "shop-api", "labels": { "app.kubernetes.io/managed-by": "deployify", "deployify/service": "api" } } },
          { "kind": "Deployment", "metadata": { "name": "api", "namespace": "shop-api" },
            "spec": { "replicas": 1, "selector": { "matchLabels": { "app": "api" } } },
            "status": { "readyReplicas": 1, "updatedReplicas": 1 } },
          { "kind": "Deployment", "metadata": { "name": "api-canary", "namespace": "shop-api" },
            "spec": { "replicas": 1, "selector": { "matchLabels": { "app": "api", "deployify/track": "canary" } } }, "status": {} }
        ] }
        """;
        const string pods = """
        { "items": [
          { "metadata": { "name": "api-1", "namespace": "shop-api", "labels": { "app": "api" } }, "spec": {},
            "status": { "phase": "Running", "conditions": [ { "type": "Ready", "status": "True" } ] } },
          { "metadata": { "name": "api-canary-1", "namespace": "shop-api", "labels": { "app": "api", "deployify/track": "canary" } }, "spec": {},
            "status": { "phase": "Running", "containerStatuses": [ { "state": { "waiting": { "reason": "CrashLoopBackOff" } } } ] } }
        ] }
        """;
        var kubectl = Cluster(managed, pods);
        await using var source = Source(kubectl);

        var set = await FirstSetAsync(source);

        set.Select(r => (r.Name, r.Parent, r.State)).ShouldBe(
        [
            ("api", null, ResourceStates.Running),
            ("api-1", "api", ResourceStates.Running),
            ("api-canary", null, ResourceStates.FailedToStart),
            ("api-canary-1", "api-canary", "CrashLoopBackOff")
        ]);

        foreach (var deployment in new[] { "api", "api-canary" })
        {
            await foreach (var _ in source.WatchLogsAsync(deployment, follow: false, Ct))
            {
            }
        }

        kubectl.Single("logs", "-n", "shop-api", "-l", "app=api,deployify/track!=canary");
        kubectl.Single("logs", "-n", "shop-api", "-l", "app=api,deployify/track=canary");
    }

    [Theory]
    [InlineData("{}", "https")]
    [InlineData("""{ "deployify/scheme": "http" }""", "http")]
    public void Urls_ComeFromHttpRoutesToo(string annotations, string scheme)
    {
        var managed = $$"""
            { "items": [
              { "kind": "Deployment", "metadata": { "name": "api", "namespace": "team" },
                "spec": { "replicas": 1, "selector": { "matchLabels": { "app": "api" } }, "template": { "metadata": { "labels": { "app": "api" } } } } },
              { "kind": "HTTPRoute", "metadata": { "name": "api.2", "namespace": "team", "annotations": {{annotations}} },
                "spec": { "hostnames": [ "example.com", "www.example.com" ],
                          "rules": [ { "matches": [ { "path": { "type": "PathPrefix", "value": "/api" } } ], "backendRefs": [ { "name": "api", "port": 8080 } ] } ] } },
              { "kind": "HTTPRoute", "metadata": { "name": "web", "namespace": "team" },
                "spec": { "hostnames": [ "example.com" ], "rules": [ { "matches": [ { "path": { "value": "/" } } ], "backendRefs": [ { "name": "web" } ] } ] } } ] }
            """;

        var (resources, _) = KubernetesResourceMapper.Map(managed, """{ "items": [] }""",
            new KubernetesTargetConfig { NamespacePrefix = "shop", Namespace = "team" }, Options);

        resources.Single().Urls.Select(u => u.Url).ShouldBe([$"{scheme}://example.com/api", $"{scheme}://www.example.com/api"]);
    }

    [Fact]
    public void Urls_OfADeployment_AreThoseOfTheServicesThatSelectItsPods()
    {
        // kubernetes.namespace: every service, and a blue-green preview, in one namespace.
        static string Deployed(string name) => $$"""
            { "kind": "Deployment", "metadata": { "name": "{{name}}", "namespace": "team" },
              "spec": { "replicas": 1, "selector": { "matchLabels": { "app": "{{name}}" } } } },
            { "kind": "Service", "metadata": { "name": "{{name}}", "namespace": "team" },
              "spec": { "selector": { "app": "{{name}}" }, "ports": [ { "name": "http", "port": 8080 } ] } }
            """;
        // A canary has no Service of its own: the service's Service sends it a share of the traffic.
        const string canary = """
            { "kind": "Deployment", "metadata": { "name": "worker-canary", "namespace": "team" },
              "spec": { "replicas": 1, "selector": { "matchLabels": { "app": "worker", "deployify/track": "canary" } } } }
            """;
        var managed = $$"""{ "items": [ {{Deployed("api")}}, {{Deployed("api-preview")}}, {{Deployed("worker")}}, {{canary}} ] }""";

        var (resources, _) = KubernetesResourceMapper.Map(managed, """{ "items": [] }""",
            new KubernetesTargetConfig { NamespacePrefix = "shop", Namespace = "team" }, Options);

        resources.Select(r => (r.Name, r.Urls.Single().Url)).ShouldBe(
        [
            ("api", "http://api.team.svc.cluster.local:8080"),
            ("api-preview", "http://api-preview.team.svc.cluster.local:8080"),
            ("worker", "http://worker.team.svc.cluster.local:8080"),
            ("worker-canary", "http://worker.team.svc.cluster.local:8080")
        ]);
    }

    [Fact]
    public async Task EnvironmentValues_CanBeHidden()
    {
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
        {
            Processes = Cluster()
        };
        var config = new EnvironmentConfig
        {
            TargetConfig = new Dictionary<string, object?> { ["kubernetes"] = JsonSerializer.SerializeToElement(new { namespacePrefix = "shop" }) }
        };
        await using var source = target.CreateResourceSource(config, new ResourceSourceOptions { ShowEnvironmentValues = false },
            NullLoggerFactory.Instance);

        var api = (await FirstSetAsync(source)).Single(r => r.Name == "api");

        api.Environment.ShouldAllBe(e => e.Value == null);
    }

    [Fact]
    public async Task Stop_RemembersTheReplicaCount_ThenScalesToZero()
    {
        var kubectl = Cluster();
        await using var source = Source(kubectl);
        await FirstSetAsync(source);

        var result = await source.ExecuteCommandAsync("api", "stop", Ct);

        result.Success.ShouldBeTrue();
        kubectl.Single("annotate", "deployment/api", "-n", "shop-api", "deployify/stopped-replicas=2", "--overwrite");
        kubectl.Single("scale", "deployment/api", "-n", "shop-api", "--replicas=0").Args.ShouldContain("prod");
        kubectl.Calls.FindIndex(c => c.Args.Contains("annotate"))
            .ShouldBeLessThan(kubectl.Calls.FindIndex(c => c.Args.Contains("scale")));
    }

    [Fact]
    public async Task Start_ScalesBackToTheRememberedCount()
    {
        var kubectl = Cluster();
        await using var source = Source(kubectl);
        await FirstSetAsync(source);

        var result = await source.ExecuteCommandAsync("worker", "start", Ct);

        result.Success.ShouldBeTrue();
        kubectl.Single("scale", "deployment/worker", "-n", "shop-worker", "--replicas=3");
        kubectl.Single("annotate", "deployment/worker", "-n", "shop-worker", "deployify/stopped-replicas-");
    }

    [Fact]
    public async Task Restart_RollsTheDeployment_OrDeletesOnePod()
    {
        var kubectl = Cluster();
        await using var source = Source(kubectl);
        await FirstSetAsync(source);

        (await source.ExecuteCommandAsync("api", "restart", Ct)).Success.ShouldBeTrue();
        (await source.ExecuteCommandAsync("api-5d8f-bbbbb", "restart", Ct)).Success.ShouldBeTrue();

        kubectl.Single("rollout", "restart", "deployment/api", "-n", "shop-api");
        kubectl.Single("delete", "pod", "api-5d8f-bbbbb", "-n", "shop-api");
    }

    [Theory]
    [InlineData("api", "stop", "scale")]
    [InlineData("api", "restart", "rollout")]
    [InlineData("api-5d8f-bbbbb", "restart", "delete")]
    public async Task AFailingKubectlCommand_IsReportedWithItsReason_NotThrown(string resource, string command, string verb)
    {
        var kubectl = Cluster().When([verb], new ProcessResult(1, "", "forbidden"));
        await using var source = Source(kubectl);
        await FirstSetAsync(source);

        var result = await source.ExecuteCommandAsync(resource, command, Ct);

        result.Success.ShouldBeFalse();
        result.Message.ShouldNotBeNull().ShouldContain("forbidden");
    }

    [Fact]
    public async Task Logs_OfADeployment_CoverAllItsPods_AndOfAPod_OnlyThatPod()
    {
        // As kubectl logs --prefix --timestamps writes them, and what it says about a container without logs yet.
        var kubectl = Cluster()
            .When(["logs"], new ProcessResult(0, "2026-11-01T10:00:00Z hello\n", ""))
            .When(["logs", "-n", "shop-api", "-l"], new ProcessResult(0, """
                [pod/api-5d8f-aaaaa/api] 2026-11-01T10:00:00.123456789Z hello [there]
                [pod/api-5d8f-bbbbb/api] 2026-11-01T10:00:01Z
                error: container "api" in pod "api-5d8f-ccccc" is waiting to start: ContainerCreating

                """, ""));
        await using var source = Source(kubectl);
        await FirstSetAsync(source);

        var lines = new List<ResourceLogLine>();
        await foreach (var line in source.WatchLogsAsync("api", follow: false, Ct))
        {
            lines.Add(line);
        }

        var podLines = new List<ResourceLogLine>();
        await foreach (var line in source.WatchLogsAsync("api-5d8f-aaaaa", follow: false, Ct))
        {
            podLines.Add(line);
        }

        // The dashboard only knows a timestamp at the start of a line.
        lines.Select(l => l.Text).ShouldBe(
        [
            "2026-11-01T10:00:00.123456789Z [pod/api-5d8f-aaaaa/api] hello [there]",
            "2026-11-01T10:00:01Z [pod/api-5d8f-bbbbb/api]",
            "error: container \"api\" in pod \"api-5d8f-ccccc\" is waiting to start: ContainerCreating"
        ]);
        podLines.ShouldBe([new ResourceLogLine("2026-11-01T10:00:00Z hello")]);
        var all = kubectl.Single("logs", "-n", "shop-api", "-l", "app=api,deployify/track!=canary", "--prefix");
        all.Args.ShouldNotContain("--follow");
        all.Args.ShouldContain("--timestamps");
        all.Args.ShouldContain("--tail=1000");
        // One pod without logs yet must not end the others'.
        all.Args.ShouldContain("--ignore-errors");
        all.Args.ShouldContain("--max-log-requests=50");
        all.Sensitive.ShouldBeTrue();
        var one = kubectl.Single("logs", "-n", "shop-api", "api-5d8f-aaaaa");
        one.Args.ShouldNotContain("--follow");
        one.Args.ShouldContain("--ignore-errors");
    }

    [Fact]
    public async Task FollowedLogs_GoOnWithContainersStartedLater()
    {
        static string Pod(string name, string status) => $$"""
            { "metadata": { "name": "{{name}}", "namespace": "shop-api", "labels": { "app": "api" } },
              "spec": { "containers": [ { "name": "api" } ] },
              "status": { "phase": "Running", "containerStatuses": [ { "name": "api", {{status}} } ] } }
            """;
        const string waiting = """ "state": { "waiting": { "reason": "ContainerCreating" } } """;
        static string Running(string id) => $$""" "containerID": "{{id}}", "state": { "running": {} } """;
        static string Crashed(string id) => $$""" "state": { "waiting": { "reason": "CrashLoopBackOff" } }, "lastState": { "terminated": { "containerID": "{{id}}" } } """;
        static string Items(params string[] pods) => $$"""{ "items": [ {{string.Join(",", pods)}} ] }""";

        var pods = Items(Pod("api-old", Running("c1")));
        var logs = 0;
        var kubectl = Cluster()
            .When(s => s.Args.Contains("pods"), _ => new ProcessResult(0, Volatile.Read(ref pods), ""))
            .When(s => s.Args.Contains("logs"), s => new ProcessResult(0, $"2026-11-01T10:00:00Z line {Interlocked.Increment(ref logs)} of {s.Args[s.Args.ToList().IndexOf("-n") + 2]}\n", ""));
        await using var source = Source(kubectl);
        await using var sets = source.WatchAsync(Ct).GetAsyncEnumerator(Ct);
        await sets.MoveNextAsync();

        async Task PollAsync(string next)
        {
            Volatile.Write(ref pods, next);
            await sets.MoveNextAsync();
            await Task.Delay(Options.PollInterval * 10, Ct);
        }

        await using var lines = source.WatchLogsAsync("api", follow: true, Ct).GetAsyncEnumerator(Ct);
        async Task<string> NextAsync()
        {
            (await lines.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeTrue();
            return lines.Current.Text;
        }

        (await NextAsync()).ShouldBe("2026-11-01T10:00:00Z line 1 of api-old");

        // The log of the old pod has ended, and the new one has none until its container starts.
        await PollAsync(Items(Pod("api-new", waiting)));
        logs.ShouldBe(1);
        await PollAsync(Items(Pod("api-new", Running("c2"))));
        (await NextAsync()).ShouldBe("2026-11-01T10:00:00Z line 2 of api-new");

        // A container that crashed is the same one, and the one started after it is another.
        await PollAsync(Items(Pod("api-new", Crashed("c2"))));
        logs.ShouldBe(2);
        await PollAsync(Items(Pod("api-new", Running("c3"))));
        (await NextAsync()).ShouldBe("2026-11-01T10:00:00Z line 3 of api-new");

        var call = kubectl.Calls.First(c => c.Args.Contains("logs"));
        call.Args.ShouldContain("--prefix");
        call.Args.ShouldContain("--follow");
        call.Args.ShouldContain("--timestamps");
        call.Args.ShouldContain("--tail=1000");
        call.Sensitive.ShouldBeTrue();

        // Once the service is gone, so is its log.
        kubectl.When(["get", "namespaces,deployments,services,ingresses,configmaps"], new ProcessResult(0, """{ "items": [] }""", ""));
        await PollAsync(Items());
        (await lines.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnreachableCluster_YieldsNoSet_InsteadOfAnEmptyOne()
    {
        var kubectl = new FakeProcessRunner { Default = new ProcessResult(1, "", "connection refused") };
        await using var source = Source(kubectl);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        var sets = 0;
        await foreach (var _ in source.WatchAsync(cts.Token))
        {
            sets++;
        }

        sets.ShouldBe(0);
        kubectl.Calls.Count.ShouldBeGreaterThan(1); // it kept trying
    }
}
