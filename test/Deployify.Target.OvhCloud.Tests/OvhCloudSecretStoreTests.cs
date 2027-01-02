using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OvhCloud.Tests;

/// <summary>The Kubernetes Secret store connects to the cluster when it's used, with the caller's token.</summary>
public sealed class OvhCloudSecretStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OvhCloudDeploymentTarget Target(FakeProcessRunner kubectl, FakeOvhApi api)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl, api) { ReadyPollInterval = TimeSpan.Zero };

    [Fact]
    public void MakingTheStore_DoesNotConnect()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("INSTALLING");
        var config = Fixtures.Config(dir.File("k.kubeconfig"));
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;

        var store = Target(new FakeProcessRunner(), api).CreateSecretStore(config, NullLogger.Instance);

        store.Description.ShouldBe("Kubernetes secret test-system/deployify-parameters");
        api.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task UsingTheStore_FetchesTheKubeconfig_ThenReadsTheSecret()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("READY");
        var kubectl = new FakeProcessRunner()
            .When(["get", "secret"], new(0, """{"data":{"db.password":"c2VjcmV0"}}""", ""));
        var config = Fixtures.Config(dir.File("k.kubeconfig"));
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        var store = Target(kubectl, api).CreateSecretStore(config, NullLogger.Instance);

        var values = await store.LoadAsync(Ct);

        values["db.password"].Reveal().ShouldBe("secret");
        var read = kubectl.Calls.Single(c => c.Args.Contains("secret"));
        read.Args.ShouldContain("--kubeconfig");
        read.Args[read.Args.ToList().IndexOf("--kubeconfig") + 1].ShouldBe(dir.File("k.kubeconfig"));
    }

    [Fact]
    public async Task WaitingForTheCluster_StopsWhenTheRunIsCanceled()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(dir.File("k.kubeconfig"));
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        var store = Target(new FakeProcessRunner(), FakeOvhApi.Cluster("INSTALLING")).CreateSecretStore(config, NullLogger.Instance);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(() => store.LoadAsync(cts.Token));
    }
}
