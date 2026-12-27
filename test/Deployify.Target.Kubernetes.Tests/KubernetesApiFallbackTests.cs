using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// The API fallback is only for running inside a cluster without kubectl. It used to start whenever
/// kubectl failed, deploy to the pod's own cluster whatever context was configured, put Namespaces at
/// a URL that doesn't exist, and log error bodies that can echo a Secret.
/// </summary>
public sealed class KubernetesApiFallbackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Records requests and answers each with <see cref="Respond"/>.</summary>
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}")
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            return Task.FromResult(Respond(request));
        }
    }

    private static KubernetesApiClient Client(RecordingHandler handler)
        => KubernetesApiClient.Create("https://kubernetes.default.svc", handler, NullLogger.Instance);

    [Fact]
    public async Task ANamespace_IsAppliedAtItsClusterWideUrl()
    {
        var handler = new RecordingHandler();

        var (ok, _) = await Client(handler).ApplyAsync("Namespace", "v1", "shop-api", "shop-api", "kind: Namespace", Ct);

        ok.ShouldBeTrue();
        handler.Requests.Single().Path.ShouldBe("/api/v1/namespaces/shop-api");
    }

    [Fact]
    public async Task ADeployment_IsAppliedInsideItsNamespace()
    {
        var handler = new RecordingHandler();

        await Client(handler).ApplyAsync("Deployment", "apps/v1", "shop-api", "api", "kind: Deployment", Ct);

        handler.Requests.Single().Path.ShouldBe("/apis/apps/v1/namespaces/shop-api/deployments/api");
    }

    [Fact]
    public async Task AnError_CarriesTheApisMessage_NotTheBody()
    {
        var handler = new RecordingHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent(
                    """{"kind":"Status","message":"Deployment.apps \"api\" is invalid: spec.replicas: Invalid value: -1","details":{"echo":"S3cret"}}""")
            }
        };

        var (ok, error) = await Client(handler).ApplyAsync("Deployment", "apps/v1", "shop-api", "api", "{}", Ct);

        ok.ShouldBeFalse();
        error.ShouldBe("Deployment api: HTTP 422: Deployment.apps \"api\" is invalid: spec.replicas: Invalid value: -1");
    }

    [Fact]
    public async Task ASecretsError_CarriesNoMessageAtAll()
    {
        // A validation message can quote the value it rejected.
        var handler = new RecordingHandler
        {
            Respond = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"kind":"Status","message":"Secret \"api-secrets\" is invalid: data[S3cret]: Invalid value"}""")
            }
        };

        var (_, error) = await Client(handler).ApplyAsync("Secret", "v1", "shop-api", "api-secrets", "{}", Ct);

        error.ShouldBe("Secret api-secrets: HTTP 422");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task WhetherTheClusterServesAnApi_IsAskedAtItsDiscoveryUrl(HttpStatusCode status, bool serves)
    {
        var handler = new RecordingHandler { Respond = _ => new HttpResponseMessage(status) };

        (await Client(handler).ServesApiAsync("route.openshift.io/v1", Ct)).ShouldBe(serves);

        handler.Requests.Single().ShouldBe((HttpMethod.Get, "/apis/route.openshift.io/v1"));
    }

    [Fact]
    public async Task AnyOtherAnswer_ToWhetherTheClusterServesAnApi_IsAnError()
    {
        var handler = new RecordingHandler { Respond = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Client(handler).ServesApiAsync("route.openshift.io/v1", Ct));

        ex.Message.ShouldContain("HTTP 403");
    }

    [Theory]
    [InlineData("prod", null, "kubernetes.context")]
    [InlineData(null, "/home/ci/.kube/prod", "kubernetes.kubeConfigPath")]
    public async Task WithAContextOrKubeconfig_TheFallbackRefuses_RatherThanUseThePodsCluster(
        string? context, string? kubeconfig, string setting)
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => KubernetesApiClient.CreateAsync(
            new KubernetesTargetConfig { Context = context, KubeConfigPath = kubeconfig }, NullLogger.Instance, Ct));

        ex.Message.ShouldContain(setting);
    }

    [Fact]
    public async Task WhenKubectlFails_ItsErrorIsTheResult_AndTheApiIsntTried()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["apply", "-R"], new ProcessResult(1, "", "Error from server (Forbidden): admission webhook \"policy\" denied the request"));
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance)
        {
            Processes = fake
        };
        var config = Fixtures.KubernetesConfig(context: "prod");
        await target.PlanAsync(Fixtures.SingleService("api"), config, dir.Path, Ct);

        var result = (await target.ApplyAsync(Fixtures.SingleService("api"), config, dir.Path, Ct)).Single();

        result.Success.ShouldBeFalse();
        result.Error.ShouldBe("Error from server (Forbidden): admission webhook \"policy\" denied the request");
    }
}
