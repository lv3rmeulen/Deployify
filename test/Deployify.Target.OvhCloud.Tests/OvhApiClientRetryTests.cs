using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace Deployify.Target.OvhCloud.Tests;

/// <summary>Answers that say to try later are retried; others aren't.</summary>
public sealed class OvhApiClientRetryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ClusterPath = "/1.0/cloud/project/proj1/kube/kube1";
    private const string ApiPath = "cloud/project/proj1/kube/kube1";
    private const string ClusterJson = """{"id":"kube1","status":"READY"}""";

    private static readonly OvhCredentials s_application = new("ak", "as", "ck", null, null);
    private static readonly OvhCredentials s_serviceAccount = new(null, null, null, "client1", "client-secret");

    private sealed record Cluster(string Id, string Status);

    private static OvhApiClient Client(FakeOvhApi api, OvhCredentials? credentials = null)
        => new("ovh-eu", credentials ?? s_application, api) { RetryDelay = TimeSpan.Zero };

    private static FakeOvhApi Api() => new FakeOvhApi().On(HttpMethod.Get, "/1.0/auth/time", "1700000000");

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task AGet_IsRetried_AfterAnAnswerThatSaysToTryLater(HttpStatusCode status)
    {
        var api = Api().OnStatuses(HttpMethod.Get, ClusterPath, ClusterJson, status, status, HttpStatusCode.OK);
        using var client = Client(api);

        var cluster = await client.GetAsync<Cluster>(ApiPath, Ct);

        cluster.Status.ShouldBe("READY");
        api.To(ClusterPath).Count().ShouldBe(3);
        api.To(ClusterPath).Select(r => r.Headers["X-Ovh-Signature"]).ShouldAllBe(s => s.StartsWith("$1$"));
    }

    [Fact]
    public async Task ARequest_GivesUp_AfterThreeAttempts()
    {
        var api = Api().OnStatuses(HttpMethod.Get, ClusterPath, ClusterJson, HttpStatusCode.ServiceUnavailable);
        using var client = Client(api);

        var ex = await Should.ThrowAsync<OvhApiException>(() => client.GetAsync<Cluster>(ApiPath, Ct));

        ex.Status.ShouldBe(HttpStatusCode.ServiceUnavailable);
        ex.Message.ShouldContain("Try again later");
        api.To(ClusterPath).Count().ShouldBe(OvhApiClient.MaxAttempts);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task OtherErrors_AreNotRetried(HttpStatusCode status)
    {
        var api = Api().OnStatuses(HttpMethod.Get, ClusterPath, ClusterJson, status);
        using var client = Client(api);

        await Should.ThrowAsync<OvhApiException>(() => client.GetAsync<Cluster>(ApiPath, Ct));

        api.To(ClusterPath).Count().ShouldBe(1);
    }

    [Fact]
    public async Task APostThatChangesSomething_IsRetriedAfterA429_ButNotAfterA503()
    {
        var busy = Api().OnStatuses(HttpMethod.Post, "/1.0/thing", ClusterJson, HttpStatusCode.TooManyRequests, HttpStatusCode.OK);
        var down = Api().OnStatuses(HttpMethod.Post, "/1.0/thing", ClusterJson, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var busyClient = Client(busy);
        using var downClient = Client(down);

        await busyClient.PostAsync<Cluster>("thing", new { name = "a" }, Ct);
        await Should.ThrowAsync<OvhApiException>(() => downClient.PostAsync<Cluster>("thing", new { name = "a" }, Ct));

        busy.To("/1.0/thing").Count().ShouldBe(2);
        down.To("/1.0/thing").Count().ShouldBe(1);
    }

    [Fact]
    public async Task AnIdempotentPost_IsRetriedAfterA503()
    {
        var api = Api().OnStatuses(HttpMethod.Post, "/1.0/thing", ClusterJson, HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var client = Client(api);

        await client.PostAsync<Cluster>("thing", body: null, Ct, idempotent: true);

        api.To("/1.0/thing").Count().ShouldBe(2);
    }

    [Fact]
    public async Task TheKubeconfig_IsFetchedAgain_AfterA503()
    {
        var api = Api().OnStatuses(HttpMethod.Post, ClusterPath + "/kubeconfig", """{"content":"apiVersion: v1"}""",
            HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var client = Client(api);
        using var dir = new TempDir();

        await new OvhKubernetesCluster(client, "proj1", "kube1").WriteKubeconfigAsync(dir.File("k"), Ct);

        api.To(ClusterPath + "/kubeconfig").Count().ShouldBe(2);
    }

    [Fact]
    public async Task TheClockAndTheToken_AreRetried()
    {
        var api = new FakeOvhApi()
            .OnStatuses(HttpMethod.Get, "/1.0/auth/time", "1700000000", HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK)
            .On(HttpMethod.Get, ClusterPath, ClusterJson);
        var tokenApi = new FakeOvhApi()
            .OnStatuses(HttpMethod.Post, "/auth/oauth2/token", """{"access_token":"tok-1","expires_in":3599}""",
                HttpStatusCode.BadGateway, HttpStatusCode.OK)
            .On(HttpMethod.Get, ClusterPath, ClusterJson);
        using var application = Client(api);
        using var serviceAccount = Client(tokenApi, s_serviceAccount);

        await application.GetAsync<Cluster>(ApiPath, Ct);
        await serviceAccount.GetAsync<Cluster>(ApiPath, Ct);

        api.To("/1.0/auth/time").Count().ShouldBe(2);
        tokenApi.To("/auth/oauth2/token").Count().ShouldBe(2);
        tokenApi.To(ClusterPath).Single().Headers["Authorization"].ShouldBe("Bearer tok-1");
    }

    [Fact]
    public void RetryAfter_IsReadInSecondsOrAsADate()
    {
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        using var seconds = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        seconds.Headers.RetryAfter = new(TimeSpan.FromSeconds(7));
        using var date = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        date.Headers.RetryAfter = new(now.AddSeconds(12));
        using var none = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        OvhApiClient.RetryAfter(seconds, now).ShouldBe(TimeSpan.FromSeconds(7));
        OvhApiClient.RetryAfter(date, now).ShouldBe(TimeSpan.FromSeconds(12));
        OvhApiClient.RetryAfter(none, now).ShouldBeNull();
    }
}
