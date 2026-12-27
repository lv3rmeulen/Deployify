using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Core.ResourceSources;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>
/// The secret store and the dashboard's resource source are made synchronously, and connect to the
/// cluster (an async login and Route check) only when they're first used, so nothing blocks a thread.
/// </summary>
public sealed class OpenShiftLazySourceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OpenShiftDeploymentTarget Target(FakeProcessRunner kubectl, CapturingLoggers? loggers = null)
        => new(Substitute.For<IPublisher>(), loggers ?? new CapturingLoggers(), kubectl);

    private static ResourceSourceOptions Fast => new() { PollInterval = TimeSpan.FromMilliseconds(5) };

    [Fact]
    public async Task TheSecretStore_LogsInWhenFirstUsed_NotWhenMade()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var config = Fixtures.TokenConfig(dir.File("k.kubeconfig"));
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        using var target = Target(kubectl);

        var store = target.CreateSecretStore(config, NullLogger.Instance);

        store.Description.ShouldBe("Kubernetes secret shop-system/deployify-parameters");
        kubectl.Calls.ShouldBeEmpty();
        File.Exists(dir.File("k.kubeconfig")).ShouldBeFalse();

        await store.LoadAsync(Ct);

        File.Exists(dir.File("k.kubeconfig")).ShouldBeTrue();
        var get = kubectl.Calls.Single(c => c.Args.Contains("secret"));
        get.Args.ShouldContain(dir.File("k.kubeconfig"));
    }

    [Fact]
    public async Task OtherSecretBackends_NeedNoConnection()
    {
        var config = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "env:DEPLOYIFY_TEST_UNSET_TOKEN" });
        config.Secrets.Backend = SecretBackendType.Vault;
        var kubectl = new FakeProcessRunner();

        // A login that can't work doesn't matter to a store that doesn't use the cluster.
        Target(kubectl).CreateSecretStore(config, NullLogger.Instance).ShouldNotBeOfType<OpenShiftSecretStore>();
        kubectl.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void TheResourceSource_IsMadeEvenWhenTheLoginCantWorkYet_AndNamesTheCluster()
    {
        var kubectl = new FakeProcessRunner();
        var config = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "env:DEPLOYIFY_TEST_UNSET_TOKEN" });

        var source = Target(kubectl).CreateResourceSource(config, Fast, NullLoggerFactory.Instance);

        source.DisplayName.ShouldBe("OpenShift (https://api.ocp.example.com:6443, shop-*)");
        kubectl.Calls.ShouldBeEmpty();
        Target(kubectl).CreateResourceSource(Fixtures.Config(kubernetes: new { namespacePrefix = "shop", context = "prod" }), Fast,
            NullLoggerFactory.Instance).DisplayName.ShouldBe("OpenShift (prod, shop-*)");
    }

    [Fact]
    public async Task TheResourceSource_KeepsTryingUntilItCanConnect_AndWarnsOnce()
    {
        // The Route check fails twice (the API not ready), then works.
        var routeChecks = 0;
        var kubectl = new FakeProcessRunner()
            .When(spec => spec.Args.Contains("/apis/route.openshift.io/v1"), _ => ++routeChecks <= 2
                ? new ProcessResult(1, "", "Error from server (NotFound): the server could not find the requested resource")
                : new ProcessResult(0, "{}", ""))
            .When(["get", "namespaces,deployments,services,ingresses,routes,configmaps"],
                new ProcessResult(0, """{ "kind": "List", "items": [] }""", ""))
            .When(["get", "pods"], new ProcessResult(0, """{ "items": [] }""", ""));
        var loggers = new CapturingLoggers();

        await using var source = Target(kubectl, loggers).CreateResourceSource(Fixtures.Config(), Fast, loggers);
        IReadOnlyList<ResourceSnapshot>? first = null;
        await foreach (var set in source.WatchAsync(Ct))
        {
            first = set;
            break;
        }

        first.ShouldNotBeNull();
        routeChecks.ShouldBe(3);
        loggers.Warnings.Count(w => w.Contains("Can't watch OpenShift")).ShouldBe(1);
    }

    [Fact]
    public async Task ACommandBeforeTheClusterCanBeUsed_Fails_RatherThanThrows()
    {
        var config = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "env:DEPLOYIFY_TEST_UNSET_TOKEN" });
        await using var source = Target(new FakeProcessRunner()).CreateResourceSource(config, Fast, NullLoggerFactory.Instance);

        var result = await source.ExecuteCommandAsync("api", "resource-restart", Ct);

        result.Success.ShouldBeFalse();
        result.Message!.ShouldContain("OPENSHIFT_TOKEN");
    }
}
