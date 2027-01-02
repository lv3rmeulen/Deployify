using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OvhCloud.Tests;

/// <summary>The admin kubeconfig Deployify fetches lives only as long as the run, unless kubeconfigPath puts it elsewhere.</summary>
public sealed class OvhCloudKubeconfigFileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OvhCloudDeploymentTarget Target(FakeOvhApi api)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, new FakeProcessRunner(), api) { ReadyPollInterval = TimeSpan.Zero };

    /// <summary>An API with a cluster of its own, so tests that use the real kubeconfig folder don't share files.</summary>
    private static (FakeOvhApi Api, string ClusterId) UniqueCluster(FakeOvhApi? api = null)
    {
        var clusterId = Guid.NewGuid().ToString();
        api = (api ?? new FakeOvhApi())
            .On(HttpMethod.Get, "/1.0/auth/time", "1700000000")
            .On(HttpMethod.Get, $"/1.0/cloud/project/proj1/kube/{clusterId}", FakeOvhApi.ClusterJson("READY"))
            .On(HttpMethod.Post, $"/1.0/cloud/project/proj1/kube/{clusterId}/kubeconfig",
                JsonSerializer.Serialize(new { content = FakeOvhApi.Kubeconfig }));
        return (api, clusterId);
    }

    private static EnvironmentConfig Config(string clusterId, string? kubeconfigPath = null)
        => Fixtures.Config(kubeconfigPath ?? "", ovhcloud: new
        {
            endpoint = "ovh-eu", projectId = "proj1", clusterId,
            applicationKey = "ak", applicationSecret = "as", consumerKey = "ck",
            kubeconfigPath
        });

    private static string KubeconfigOf(EnvironmentConfig connected)
        => KubernetesDeploymentTarget.GetConfig(connected).KubeConfigPath!;

    [Fact]
    public void TheDefaultPath_IsPerClusterAndRun()
    {
        var path = OvhCloudDeploymentTarget.DefaultKubeconfigPath("proj/1", "kube 1");

        Path.GetFileName(path).ShouldMatch($@"^proj_1-kube_1-[0-9a-f]{{16}}-{Environment.ProcessId}\.kubeconfig$");
        Path.GetDirectoryName(path).ShouldBe(OvhCloudDeploymentTarget.DefaultKubeconfigDirectory());
        OvhCloudDeploymentTarget.DefaultKubeconfigPath("proj/1", "kube 2").ShouldNotBe(path);
        Regex.IsMatch(Path.GetFileName(path), @"-[0-9a-f]{16}-(?<pid>[0-9]+)\.kubeconfig$").ShouldBeTrue();
    }

    [Fact]
    public async Task WhenTheRunEnds_ItsKubeconfigIsDeleted_ButNotOneAtAKubeconfigPath()
    {
        using var dir = new TempDir();
        var (api, clusterId) = UniqueCluster();
        var target = Target(api);
        var ownPath = KubeconfigOf(await target.ConnectAsync(Config(clusterId), Ct));
        var (_, otherClusterId) = UniqueCluster(api);
        var userPath = KubeconfigOf(await target.ConnectAsync(Config(otherClusterId, dir.File("mine.kubeconfig")), Ct));
        File.Exists(ownPath).ShouldBeTrue();
        ownPath.ShouldStartWith(OvhCloudDeploymentTarget.DefaultKubeconfigDirectory());

        target.Dispose();

        File.Exists(ownPath).ShouldBeFalse();
        File.Exists(userPath).ShouldBeTrue();
    }

    [Fact]
    public async Task AfterDispose_ConnectingAgain_FetchesTheKubeconfigAgain()
    {
        var (api, clusterId) = UniqueCluster();
        using var target = Target(api);
        await target.ConnectAsync(Config(clusterId), Ct);
        target.Dispose();

        var path = KubeconfigOf(await target.ConnectAsync(Config(clusterId), Ct));

        File.Exists(path).ShouldBeTrue();
        api.To($"/1.0/cloud/project/proj1/kube/{clusterId}/kubeconfig").ShouldNotBeEmpty();
        target.Dispose();
        File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public void KubeconfigsThatEndedRunsLeft_AreSwept()
    {
        using var dir = new TempDir();
        var now = DateTime.UtcNow;
        var ended = dir.File("proj1-kube1-0123456789abcdef-99999.kubeconfig");
        var running = dir.File("proj1-kube1-0123456789abcdef-12345.kubeconfig");
        var olderDeployify = dir.File("proj1-kube1.kubeconfig");
        foreach (var file in new[] { ended, running, olderDeployify })
        {
            File.WriteAllText(file, "x");
        }

        File.SetLastWriteTimeUtc(olderDeployify, now - TimeSpan.FromDays(2));

        var deleted = KubeconfigFiles.Sweep(dir.Path, now, pid => pid == 12345 ? now - TimeSpan.FromHours(1) : null);

        deleted.ShouldBe([ended, olderDeployify], ignoreOrder: true);
        File.Exists(running).ShouldBeTrue();
    }
}
