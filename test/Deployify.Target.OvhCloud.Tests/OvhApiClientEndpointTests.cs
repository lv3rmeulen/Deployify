using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Deployify.Target.OvhCloud.Tests;

/// <summary>A service account's secret only goes to a token endpoint that is known or configured.</summary>
public sealed class OvhApiClientEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OvhCredentials s_application = new("ak", "as", "ck", null, null);
    private static readonly OvhCredentials s_serviceAccount = new(null, null, null, "client1", "client-secret");

    private sealed record Cluster(string Id, string Status);

    [Theory]
    [InlineData("https://api.example.com/1.0")]
    [InlineData("https://proxy.ovhcloud.com.example.net/1.0")]
    [InlineData("https://my-ca.api.ovh.com.internal/1.0")]
    public void AnotherHost_GetsNoTokenUrl(string endpoint)
        => OvhApiClient.ResolveEndpoint(endpoint).Token.ShouldBeNull();

    [Fact]
    public void ATokenUrl_ComesFirst()
    {
        OvhApiClient.ResolveEndpoint("https://api.example.com/1.0", "https://auth.example.com/oauth2/token").Token!.AbsoluteUri
            .ShouldBe("https://auth.example.com/oauth2/token");
        OvhApiClient.ResolveEndpoint("ovh-eu", "https://auth.example.com/oauth2/token").Token!.AbsoluteUri
            .ShouldBe("https://auth.example.com/oauth2/token");
    }

    [Theory]
    [InlineData("http://auth.example.com/oauth2/token")]
    [InlineData("not a url")]
    public void ATokenUrl_MustBeHttps(string tokenUrl)
        => Should.Throw<InvalidOperationException>(() => OvhApiClient.ResolveEndpoint("ovh-eu", tokenUrl))
            .Message.ShouldContain("tokenUrl");

    [Fact]
    public void AServiceAccount_OnAnotherHost_NeedsATokenUrl()
        => Should.Throw<InvalidOperationException>(() => new OvhApiClient("https://api.example.com/1.0", s_serviceAccount))
            .Message.ShouldContain("tokenUrl");

    [Fact]
    public void AnApplication_OnAnotherHost_NeedsNoTokenUrl()
    {
        using var client = new OvhApiClient("https://api.example.com/1.0", s_application);
    }

    [Fact]
    public async Task AServiceAccount_GetsItsTokenFromTheTokenUrl()
    {
        var api = new FakeOvhApi()
            .On(HttpMethod.Post, "/oauth2/token", """{"access_token":"tok-1","expires_in":3599}""")
            .On(HttpMethod.Get, "/1.0/cloud/project/proj1/kube/kube1", """{"id":"kube1","status":"READY"}""");
        using var client = new OvhApiClient("https://api.example.com/1.0", s_serviceAccount, api,
            tokenUrl: "https://auth.example.com/oauth2/token");

        await client.GetAsync<Cluster>("cloud/project/proj1/kube/kube1", Ct);

        api.To("/oauth2/token").Single().Uri.Host.ShouldBe("auth.example.com");
        api.Requests.ShouldNotContain(r => r.Uri.Host.EndsWith("ovh.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheTarget_PassesTheConfiguredTokenUrl()
    {
        using var dir = new TempDir();
        var api = FakeOvhApi.Cluster("READY")
            .On(HttpMethod.Post, "/oauth2/token", """{"access_token":"tok-1","expires_in":3599}""");
        var target = new OvhCloudDeploymentTarget(
            NSubstitute.Substitute.For<Core.Interfaces.IPublisher>(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            new Deployify.Tests.Shared.FakeProcessRunner(), api);
        var config = Fixtures.Config(dir.File("k.kubeconfig"), ovhcloud: new
        {
            endpoint = "https://eu.api.ovh.com/1.0", tokenUrl = "https://auth.example.com/oauth2/token",
            projectId = "proj1", clusterId = "kube1", clientId = "client1", clientSecret = "client-secret",
            kubeconfigPath = dir.File("k.kubeconfig")
        });

        await target.ConnectAsync(config, Ct);

        api.To("/oauth2/token").Single().Uri.Host.ShouldBe("auth.example.com");
    }
}
