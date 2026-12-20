using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// The Ingress sends every path to the service as it is (it used to rewrite every request to "/"),
/// serves HTTPS when asked, and points at the external plain-HTTP endpoint.
/// </summary>
public sealed class KubernetesIngressTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentConfig Config(object? extra = null)
    {
        var config = Fixtures.KubernetesConfig(domain: "example.com");
        if (extra is not null)
        {
            var k8s = JsonSerializer.SerializeToNode(KubernetesDeploymentTarget.GetConfig(config), Deployify.Core.Models.TargetConfigJsonOptions.Default)!.AsObject();
            foreach (var (key, value) in JsonSerializer.SerializeToNode(extra)!.AsObject())
            {
                k8s[key] = value?.DeepClone();
            }

            config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(k8s);
        }

        return config;
    }

    private static async Task<string> IngressAsync(EnvironmentConfig config, AspireManifest? manifest = null)
    {
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            manifest ?? Fixtures.SingleService("api", external: true), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single();
        return KubernetesManifestGenerator.Render(svc).Single(f => f.FileName == "ingress.yaml").Content;
    }

    [Fact]
    public async Task ByDefault_PathsArentRewritten_AndThereIsNoTls()
    {
        var ingress = await IngressAsync(Config());

        ingress.ShouldNotContain("rewrite-target");
        ingress.ShouldNotContain("annotations");
        ingress.ShouldNotContain("tls:");
        ingress.ShouldContain("pathType: Prefix");
    }

    [Fact]
    public async Task ACertificateSecret_WithoutCertManager_IsUsedAsItIs()
    {
        var ingress = await IngressAsync(Config(new { ingressTls = new { secretName = "wildcard-example-com" } }));

        ingress.ShouldContain("secretName: \"wildcard-example-com\"");
        ingress.ShouldContain("- api.example.com");
        ingress.ShouldNotContain("cert-manager");
    }

    [Fact]
    public async Task AClusterIssuer_GetsEachHostACertificate_InASecretOfItsOwn()
    {
        var ingress = await IngressAsync(Config(new { ingressTls = new { clusterIssuer = "letsencrypt-prod" } }));

        ingress.ShouldContain("cert-manager.io/cluster-issuer: \"letsencrypt-prod\"");
        ingress.ShouldContain("secretName: \"api-tls\"");
    }

    [Fact]
    public async Task IngressTls_WithNeitherSetting_IsAnError()
        => (await Should.ThrowAsync<InvalidOperationException>(() => IngressAsync(Config(new { ingressTls = new { } }))))
            .Message.ShouldContain("clusterIssuer");

    [Fact]
    public async Task TheBackend_IsTheExternalPlainHttpEndpoint()
    {
        // A project with http and https (both external, as WithExternalHttpEndpoints makes them) and an
        // internal admin endpoint listed first.
        var manifest = new AspireManifest
        {
            Resources = new Dictionary<string, AspireResource>
            {
                ["api"] = new()
                {
                    Type = "project.v0",
                    Path = "Api/Api.csproj",
                    Bindings = new Dictionary<string, AspireBinding>
                    {
                        ["admin"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 9090 },
                        ["https"] = new() { Scheme = "https", Protocol = "tcp", Transport = "http", TargetPort = 8443, IsExternal = true },
                        ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080, IsExternal = true }
                    }
                }
            }
        };

        var ingress = await IngressAsync(Config(), manifest);

        ingress.ShouldContain("name: http");
        ingress.ShouldNotContain("name: admin");
        ingress.ShouldNotContain("name: https");
    }
}
