using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OvhCloud.Tests;

/// <summary>Reaching the cluster: service accounts, waiting, giving up, stopping, and kubectl.</summary>
public sealed class OvhCloudConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ClusterPath = "/1.0/cloud/project/proj1/kube/kube1";

    private static OvhCloudDeploymentTarget Target(FakeProcessRunner kubectl, FakeOvhApi api)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl, api) { ReadyPollInterval = TimeSpan.Zero };

    [Fact]
    public async Task AServiceAccount_FetchesTheKubeconfig_WithABearerToken()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("READY")
            .On(HttpMethod.Post, "/auth/oauth2/token", """{"access_token":"tok-1","token_type":"Bearer","expires_in":3599}""");
        var config = Fixtures.Config(dir.File("k.kubeconfig"), ovhcloud: new
        {
            endpoint = "ovh-eu", projectId = "proj1", clusterId = "kube1",
            clientId = "client1", clientSecret = "client-secret", kubeconfigPath = dir.File("k.kubeconfig")
        });

        await Target(new FakeProcessRunner(), api).ConnectAsync(config, Ct);

        api.To("/auth/oauth2/token").Single().Uri.Host.ShouldBe("www.ovh.com");
        api.To(ClusterPath).ShouldAllBe(r => r.Headers["Authorization"] == "Bearer tok-1");
        api.To(ClusterPath + "/kubeconfig").Single().Headers["Authorization"].ShouldBe("Bearer tok-1");
        api.Requests.ShouldNotContain(r => r.Headers.ContainsKey("X-Ovh-Signature"));
        api.To("/1.0/auth/time").ShouldBeEmpty();
    }

    [Fact]
    public async Task AClusterStillInstalling_StopsTheRun_AfterTheTimeout()
    {
        var cluster = new OvhKubernetesCluster(
            new OvhApiClient("ovh-eu", new OvhCredentials("ak", "as", "ck", null, null), FakeOvhApi.Cluster("INSTALLING")),
            "proj1", "kube1");

        var ex = await Should.ThrowAsync<TimeoutException>(() => cluster.WaitUntilReadyAsync(
            wait: true, TimeSpan.Zero, TimeSpan.Zero, NullLogger.Instance, ct: Ct));

        ex.Message.ShouldContain("still INSTALLING");
    }

    [Fact]
    public async Task WithoutWaiting_OnlyReadyPasses()
    {
        var cluster = new OvhKubernetesCluster(
            new OvhApiClient("ovh-eu", new OvhCredentials("ak", "as", "ck", null, null), FakeOvhApi.Cluster("INSTALLING", "READY")),
            "proj1", "kube1");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => cluster.WaitUntilReadyAsync(
            wait: false, TimeSpan.FromMinutes(10), TimeSpan.Zero, NullLogger.Instance, ct: Ct));

        ex.Message.ShouldContain("INSTALLING, not READY");
    }

    [Fact]
    public async Task WaitingForTheCluster_StopsWhenTheRunIsCanceled()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("INSTALLING");
        var target = Target(new FakeProcessRunner(), api);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(() => target.ConnectAsync(Fixtures.Config(dir.File("k.kubeconfig")), cts.Token));

        api.To(ClusterPath + "/kubeconfig").ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutKubectl_NothingTurnsToTheClusterDeployifyRunsIn()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        kubectl.Missing.Add("kubectl");
        var target = Target(kubectl, FakeOvhApi.Cluster("READY"));
        var config = Fixtures.Config(dir.File("k.kubeconfig"));

        var (ok, error) = await target.PingAsync(config, Ct);
        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        ok.ShouldBeFalse();
        error!.ShouldContain("kubectl was not found");
        error!.ShouldContain("kubeConfigPath");
        results.ShouldAllBe(r => !r.Success);
    }
}
