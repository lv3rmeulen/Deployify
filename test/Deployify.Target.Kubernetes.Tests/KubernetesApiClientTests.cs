using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// The in-cluster API client, used when kubectl isn't installed: the URLs it calls, what it makes
/// of the answers, and that a failure is an error, never "nothing there".
/// </summary>
public sealed class KubernetesApiClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers each request from <see cref="Respond"/>, and records it.</summary>
    private sealed class Api : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? ContentType, string Body)> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => Json("{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Content?.Headers.ContentType?.MediaType, body));
            return Respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static KubernetesApiClient Client(Api api)
        => KubernetesApiClient.Create("https://kubernetes.default.svc", api, NullLogger.Instance);

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    // ── Ping ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ping_IsTrueOnlyWhenTheApiAnswers()
    {
        var api = new Api();
        using var client = Client(api);

        (await client.PingAsync(Ct)).ShouldBeTrue();
        api.Requests.Single().PathAndQuery.ShouldBe("/api/v1");

        api.Respond = _ => Json("{}", HttpStatusCode.Unauthorized);
        (await client.PingAsync(Ct)).ShouldBeFalse();

        api.Respond = _ => throw new HttpRequestException("connection refused");
        (await client.PingAsync(Ct)).ShouldBeFalse();
    }

    // ── Namespaces ────────────────────────────────────────────────────────────

    [Fact]
    public async Task OwnedNamespaces_AreAskedForByLabel_AndKeptToThePrefix()
    {
        var api = new Api { Respond = _ => Json(KubernetesNamespaceList.Json(("shop-api", "api"), ("shop-staging-api", "api"))) };
        using var client = Client(api);

        var owned = await client.GetOwnedNamespacesAsync("shop", Ct);

        owned.ShouldBe(["shop-api"]);
        api.Requests.Single().PathAndQuery.ShouldBe(
            "/api/v1/namespaces?labelSelector=app.kubernetes.io%2Fmanaged-by%3Ddeployify");
    }

    [Fact]
    public async Task OwnedNamespaces_ThatCantBeListed_AreAnError_NotAnEmptyCluster()
    {
        using var client = Client(new Api { Respond = _ => Json("{}", HttpStatusCode.Forbidden) });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.GetOwnedNamespacesAsync("shop", Ct));

        ex.Message.ShouldBe("Could not list namespaces: HTTP 403");
    }

    [Fact]
    public async Task NamespaceLabels_AreNullForAMissingNamespace_AndAnErrorOtherwise()
    {
        var api = new Api { Respond = _ => Json("""{"metadata":{"labels":{"deployify/service":"api"}}}""") };
        using var client = Client(api);

        (await client.GetNamespaceLabelsAsync("shop-api", Ct))!["deployify/service"].ShouldBe("api");
        api.Requests.Single().PathAndQuery.ShouldBe("/api/v1/namespaces/shop-api");

        api.Respond = _ => Json("{}", HttpStatusCode.NotFound);
        (await client.GetNamespaceLabelsAsync("shop-api", Ct)).ShouldBeNull();

        api.Respond = _ => Json("{}", HttpStatusCode.InternalServerError);
        await Should.ThrowAsync<InvalidOperationException>(() => client.GetNamespaceLabelsAsync("shop-api", Ct));
    }

    // ── Secrets ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task SecretData_IsDecoded()
    {
        var api = new Api { Respond = _ => Json($$$"""{"data":{"pg-password":"{{{B64("S3cret")}}}"}}""") };
        using var client = Client(api);

        var data = await client.GetSecretDataAsync("shop-api", "api-secrets", Ct);

        data!["pg-password"].Reveal().ShouldBe("S3cret");
        api.Requests.Single().PathAndQuery.ShouldBe("/api/v1/namespaces/shop-api/secrets/api-secrets");
    }

    [Fact]
    public async Task SecretData_OfAMissingSecret_IsNull_AndAFailureNamesOnlyTheStatus()
    {
        var api = new Api { Respond = _ => Json("{}", HttpStatusCode.NotFound) };
        using var client = Client(api);

        (await client.GetSecretDataAsync("shop-api", "api-secrets", Ct)).ShouldBeNull();

        api.Respond = _ => Json("""{"kind":"Status","message":"secrets is forbidden: S3cret"}""", HttpStatusCode.Forbidden);
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.GetSecretDataAsync("shop-api", "api-secrets", Ct));
        ex.Message.ShouldBe("Could not read secret shop-api/api-secrets: HTTP 403");
    }

    [Fact]
    public async Task SecretShape_HasTheKeysAndTheAnnotation_NeverAValue()
    {
        var body = $$$"""
            {"metadata":{"annotations":{"kubectl.kubernetes.io/last-applied-configuration":"{}"}},
             "data":{"a":"{{{B64("one")}}}","b":"{{{B64("two")}}}"}}
            """;
        var api = new Api { Respond = _ => Json(body) };
        using var client = Client(api);

        var shape = await client.GetSecretShapeAsync("shop-api", "api-secrets", Ct);

        shape!.Keys.ShouldBe(["a", "b"]);
        shape.HasLastApplied.ShouldBeTrue();
        api.Respond = _ => Json("{}", HttpStatusCode.NotFound);
        (await client.GetSecretShapeAsync("shop-api", "api-secrets", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task PatchSecret_SendsAMergePatch_AndThrowsOnFailure()
    {
        var api = new Api();
        using var client = Client(api);

        await client.PatchSecretAsync("shop-api", "api-secrets", """{"data":{"old":null}}""", Ct);

        var patch = api.Requests.Single();
        patch.Method.ShouldBe(HttpMethod.Patch);
        patch.PathAndQuery.ShouldBe("/api/v1/namespaces/shop-api/secrets/api-secrets");
        patch.ContentType.ShouldBe("application/merge-patch+json");
        patch.Body.ShouldBe("""{"data":{"old":null}}""");

        api.Respond = _ => Json("{}", HttpStatusCode.Conflict);
        await Should.ThrowAsync<InvalidOperationException>(() => client.PatchSecretAsync("shop-api", "api-secrets", "{}", Ct));
    }

    // ── Versions and server-side apply ────────────────────────────────────────

    [Fact]
    public async Task ResourceVersion_IsNullOnlyForAMissingObject()
    {
        var api = new Api { Respond = _ => Json("""{"metadata":{"resourceVersion":"42"}}""") };
        using var client = Client(api);

        (await client.GetResourceVersionAsync("Secret", "shop-api", "api-secrets", Ct)).ShouldBe("42");

        api.Respond = _ => Json("{}", HttpStatusCode.NotFound);
        (await client.GetResourceVersionAsync("Secret", "shop-api", "api-secrets", Ct)).ShouldBeNull();

        // Not "it doesn't exist": a restart decision compares this version before and after.
        api.Respond = _ => Json("{}", HttpStatusCode.Forbidden);
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => client.GetResourceVersionAsync("Secret", "shop-api", "api-secrets", Ct));
        ex.Message.ShouldBe("Could not read Secret shop-api/api-secrets: HTTP 403");
    }

    [Fact]
    public async Task ServerSideApply_PatchesAsDeployify_AndReturnsTheNewVersion()
    {
        var api = new Api { Respond = _ => Json("""{"metadata":{"resourceVersion":"43"}}""") };
        using var client = Client(api);
        var secret = KubernetesSecretManifest.Build("shop-api", "api-secrets",
            new Dictionary<string, SensitiveValue> { ["pg-password"] = new("S3cret") });

        var version = await client.ServerSideApplyAsync(secret, Ct);

        version.ShouldBe("43");
        var apply = api.Requests.Single();
        apply.Method.ShouldBe(HttpMethod.Patch);
        apply.PathAndQuery.ShouldBe("/api/v1/namespaces/shop-api/secrets/api-secrets?fieldManager=deployify&force=true");
        apply.ContentType.ShouldBe("application/apply-patch+yaml");
        JsonNode.Parse(apply.Body)!["data"]!["pg-password"]!.GetValue<string>().ShouldBe(B64("S3cret"));
    }

    [Fact]
    public async Task ServerSideApply_OfANamespace_UsesItsClusterWideUrl()
    {
        var api = new Api { Respond = _ => Json("""{"metadata":{"resourceVersion":"1"}}""") };
        using var client = Client(api);

        await client.ServerSideApplyAsync(KubernetesSecretManifest.Namespace("shop-api", new Dictionary<string, string>()), Ct);

        api.Requests.Single().PathAndQuery.ShouldStartWith("/api/v1/namespaces/shop-api?");
    }

    [Fact]
    public async Task ServerSideApply_ThatFails_ReportsTheStatus_NotTheBody()
    {
        // The body can echo the object sent: a Secret's values.
        var api = new Api { Respond = _ => Json("""{"kind":"Status","message":"invalid: data.pg-password: S3cret"}""", HttpStatusCode.UnprocessableEntity) };
        using var client = Client(api);
        var secret = KubernetesSecretManifest.Build("shop-api", "api-secrets",
            new Dictionary<string, SensitiveValue> { ["pg-password"] = new("S3cret") });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.ServerSideApplyAsync(secret, Ct));

        ex.Message.ShouldBe("Kubernetes API apply failed: HTTP 422");
    }
}
