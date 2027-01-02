using System;
using System.Linq;
using System.Net;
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

/// <summary>Validate fails on settings that can never deploy, and only warns about a cluster it can't reach.</summary>
public sealed class OvhCloudValidateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OvhCloudDeploymentTarget Target(FakeOvhApi api)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, new FakeProcessRunner(), api) { ReadyPollInterval = TimeSpan.Zero };

    private static string Error(System.Collections.Generic.IReadOnlyList<ValidationResult> results)
        => results.Single(r => !r.IsValid).Errors.Single();

    [Fact]
    public async Task MissingCredentials_AreAnError()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("READY");
        var config = Fixtures.Config(dir.File("k"), ovhcloud: new { endpoint = "ovh-eu", projectId = "proj1", clusterId = "kube1" });

        var results = await Target(api).ValidateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        Error(results).ShouldContain("OVH_APPLICATION_KEY");
        results.Single(r => !r.IsValid).ArtifactName.ShouldBe("targetConfig.ovhcloud");
        results.ShouldContain(r => r.IsValid && r.ArtifactName.EndsWith("deployment.yaml", StringComparison.Ordinal));
        api.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoClusterAndNoKubeconfig_IsAnError()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(dir.File("k"), ovhcloud: new { endpoint = "ovh-eu", applicationKey = "ak" });

        var results = await Target(new FakeOvhApi()).ValidateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        Error(results).ShouldContain("clusterId");
    }

    [Fact]
    public async Task AnUnknownEndpoint_IsAnError()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(dir.File("k"), ovhcloud: new
        {
            endpoint = "ovh-mars", projectId = "proj1", clusterId = "kube1",
            applicationKey = "ak", applicationSecret = "as", consumerKey = "ck"
        });

        var results = await Target(new FakeOvhApi()).ValidateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        Error(results).ShouldContain("ovh-mars");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task CredentialsTheApiRefuses_AreAnError(HttpStatusCode status)
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("READY").On(HttpMethod.Get, "/1.0/cloud/project/proj1/kube/kube1",
            """{"message":"This call has not been granted"}""", status);

        var results = await Target(api).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(dir.File("k")), dir.File("out"), Ct);

        Error(results).ShouldContain("This call has not been granted");
    }

    [Theory]
    [InlineData("ERROR")]
    [InlineData("SUSPENDED")]
    public async Task AClusterThatCantBeUsedNow_IsOnlyAWarning(string status)
    {
        using var dir = new TempDir();

        var results = await Target(FakeOvhApi.Cluster(status))
            .ValidateAsync(Fixtures.Manifest(), Fixtures.Config(dir.File("k")), dir.File("out"), Ct);

        results.ShouldNotBeEmpty();
        results.ShouldAllBe(r => r.IsValid);
    }

    [Fact]
    public async Task ADownloadedKubeconfig_NeedsNoCredentials()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(dir.File("k"), ovhcloud: new { endpoint = "ovh-eu" },
            kubernetes: new { namespacePrefix = "test", kubeConfigPath = dir.File("downloaded.yml") });

        var results = await Target(new FakeOvhApi()).ValidateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        results.ShouldAllBe(r => r.IsValid);
    }
}
