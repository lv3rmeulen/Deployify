using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes.Manifests;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>Hosts and paths of a service's own, through an Ingress, a Gateway or an OpenShift Route.</summary>
public sealed class KubernetesHostsTests
{
    /// <summary>A web and an api, both public, with the settings of the AppHost for each.</summary>
    private static async Task<IReadOnlyList<KubernetesServiceManifest>> ServicesAsync(
        string settings, Action<KubernetesServiceSettings>? web = null, Action<KubernetesServiceSettings>? api = null, ILogger? logger = null,
        bool external = true)
    {
        static AspireResource Resource(bool external) => new()
        {
            Type = "project.v0",
            Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080, IsExternal = external } }
        };
        var manifest = new AspireManifest { Resources = new() { ["web"] = Resource(external), ["api"] = Resource(external) } };
        foreach (var (name, configure) in new[] { ("web", web), ("api", api) })
        {
            if (configure is not null)
            {
                var own = new KubernetesServiceSettings();
                configure(own);
                manifest.Resources[name].Annotations = new()
                {
                    [TargetSettings.Annotation(KubernetesServiceSettings.ManifestKey)] = own.ToManifest().ToJsonString()
                };
            }
        }

        var config = Fixtures.KubernetesConfig();
        config.TargetConfig["kubernetes"] = JsonDocument.Parse($$"""{ "namespacePrefix": "shop", {{settings}} }""").RootElement;
        return await new KubernetesManifestGenerator(logger).GenerateAsync(
            manifest, config, KubernetesDeploymentTarget.GetConfig(config), TestContext.Current.CancellationToken);
    }

    private static string File(KubernetesServiceManifest svc, string name)
        => KubernetesManifestBuilder.ToText(KubernetesManifestBuilder.Build(svc).Single(f => f.FileName == name).Model).ReplaceLineEndings("\n");

    private static string[] Files(KubernetesServiceManifest svc)
        => [.. KubernetesManifestBuilder.Build(svc).Select(f => f.FileName).Where(f => f is not ("namespace.yaml" or "deployment.yaml" or "service.yaml"))];

    private const string Domain = "\"ingressBaseDomain\": \"example.com\"";

    private const string Gateway = Domain + ", \"gateway\": { \"name\": \"public\", \"namespace\": \"gateways\", \"sectionName\": \"https\" }";

    [Fact]
    public async Task AnIngress_HasEveryHost_WithItsPaths_AndOneCertificate()
    {
        var web = (await ServicesAsync(Domain + ", \"ingressTls\": { \"clusterIssuer\": \"le\" }",
            k8s => k8s.AddHost("example.com").AddHost("WWW.example.com.").AddHost("example.com", "/blog/")))[0];

        var yaml = File(web, "ingress.yaml");
        yaml.ShouldContain("""
              tls:
                - hosts:
                    - example.com
                    - www.example.com
                  secretName: "web-tls"
              rules:
                - host: example.com
                  http:
                    paths:
                      - path: /
                        pathType: Prefix
                        backend:
                          service:
                            name: web
                            port:
                              name: http
                      - path: /blog
            """.ReplaceLineEndings("\n"));
        yaml.ShouldNotContain("web.example.com");
    }

    [Fact]
    public async Task OwnHosts_NeedNoBaseDomain()
        => (await ServicesAsync("\"generateIngress\": true", k8s => k8s.AddHost("shop.com"))).Select(s => s.HasIngress).ShouldBe([true, false]);

    [Theory]
    [InlineData("""[ { "host": "shop.com" }, { "host": "www.shop.com", "path": "/x" } ]""", "shop.com www.shop.com/x")]
    [InlineData("[]", "web.example.com")] // takes the AppHost's away
    public async Task TheEnvironmentsHosts_ReplaceTheAppHosts(string hosts, string expected)
    {
        var web = (await ServicesAsync(Domain + $", \"services\": {{ \"web\": {{ \"hosts\": {hosts} }} }}", k8s => k8s.AddHost("www.example.com")))[0];

        string.Join(' ', web.Hosts).ShouldBe(expected);
    }

    [Theory]
    [InlineData("www.example.com", "www-pr-42.example.com")]
    [InlineData("example.com", "pr-42.example.com")]
    [InlineData("a.b.example.com", "a-pr-42.b.example.com")]
    [InlineData("www.shop.com", "www-shop-com-pr-42.example.com")]
    [InlineData("notexample.com", "notexample-com-pr-42.example.com")]
    [InlineData("*.example.com", "*.pr-42.example.com")]
    [InlineData("*.t.example.com", "*.t-pr-42.example.com")]
    public void APrEnvironment_HasItsOwnVersionOfAHost(string host, string expected)
    {
        KubernetesHosts.Scoped(host, "-pr-42", "example.com").ShouldBe(expected);
        KubernetesHosts.Scoped(host, null, "example.com").ShouldBe(host);
    }

    [Fact]
    public async Task InAPrEnvironment_ServicesStillShareAHost_AndTheBasesIsNeverClaimed()
    {
        // As env add --extends leaves it: the base's own hosts, and a suffix.
        var services = await ServicesAsync(
            Domain + """, "ingressHostSuffix": "-pr-42", "services": { "api": { "hosts": [ { "host": "www.example.com", "path": "/api" } ] } }""",
            web: k8s => k8s.AddHost("www.example.com"));

        services.SelectMany(s => s.Hosts).Select(h => h.ToString()).ShouldBe(["www-pr-42.example.com", "www-pr-42.example.com/api"]);
    }

    [Fact]
    public async Task APrEnvironment_WithoutADomain_LeavesTheHostOut_AndSaysSo()
    {
        using var loggers = new WarningLoggers();

        var web = (await ServicesAsync("\"ingressHostSuffix\": \"-pr-42\"", k8s => k8s.AddHost("www.example.com"), logger: loggers.CreateLogger("t")))[0];

        web.HasIngress.ShouldBeFalse();
        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("no ingressBaseDomain");
    }

    [Fact]
    public async Task HostsWithIngressesTurnedOff_AreWarnedAbout()
    {
        using var loggers = new WarningLoggers();

        await ServicesAsync("\"generateIngress\": false", k8s => k8s.AddHost("www.example.com"), logger: loggers.CreateLogger("t"));

        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("generateIngress is false");
    }

    [Fact]
    public async Task TwoServices_CanShareAHost_ButNotAPath()
    {
        (await ServicesAsync(Domain, k8s => k8s.AddHost("example.com"), k8s => k8s.AddHost("example.com", "/api"))).Count.ShouldBe(2);

        (await Should.ThrowAsync<InvalidOperationException>(() => ServicesAsync(Domain, api: k8s => k8s.AddHost("web.example.com"))))
            .Message.ShouldContain("'web' and 'api' are both served at web.example.com");
    }

    [Theory]
    [InlineData("https://example.com", "/", "isn't a DNS name")]
    [InlineData("example.com:8080", "/", "isn't a DNS name")]
    [InlineData("localhost", "/", "isn't a DNS name")]
    [InlineData("example.com", "api", "must start with '/'")]
    [InlineData("example.com", "/api/*", "must start with '/'")]
    [InlineData("example.com", "/a//b", "must start with '/'")]
    [InlineData("example.com", "/a/../b", "must start with '/'")]
    public async Task AHostOrPathThatCantWork_Stops(string host, string path, string why)
        => (await Should.ThrowAsync<InvalidOperationException>(() => ServicesAsync(Domain, k8s => k8s.AddHost(host, path)))).Message.ShouldContain(why);

    [Fact]
    public async Task HostsWithoutAnExternalEndpoint_Stop()
        => (await Should.ThrowAsync<InvalidOperationException>(() => ServicesAsync(Domain, k8s => k8s.AddHost("example.com"), external: false)))
            .Message.ShouldContain("WithExternalHttpEndpoints");

    [Fact]
    public async Task AServicesIngressAnnotations_GoOverTheEnvironments()
    {
        var web = (await ServicesAsync(Domain + """, "ingressAnnotations": { "a": "1", "b": "1" }""", k8s => k8s.IngressAnnotations["b"] = "2"))[0];

        web.IngressAnnotations.ShouldBe(new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
    }

    // ── Gateway API ───────────────────────────────────────────────────────────

    [Fact]
    public async Task WithAGateway_EachPathIsAnHttpRoute_AndThereIsNoIngress()
    {
        var services = await ServicesAsync(Gateway + ", \"generateIngress\": false",
            k8s => k8s.AddHost("example.com").AddHost("www.example.com").AddHost("example.com", "/blog"));

        Files(services[0]).ShouldBe(["httproute.yaml", "httproute-2.yaml"]);
        File(services[0], "httproute.yaml").ShouldBe("""
            apiVersion: gateway.networking.k8s.io/v1
            kind: HTTPRoute
            metadata:
              name: web
              namespace: shop-web
              labels:
                app: web
                app.kubernetes.io/managed-by: deployify
            spec:
              parentRefs:
                - name: "public"
                  namespace: "gateways"
                  sectionName: "https"
              hostnames:
                - "example.com"
                - "www.example.com"
              rules:
                - matches:
                    - path:
                        type: PathPrefix
                        value: "/"
                  backendRefs:
                    - name: web
                      port: 8080

            """.ReplaceLineEndings("\n"));
        File(services[0], "httproute-2.yaml").ShouldContain("name: web.2\n");
        File(services[1], "httproute.yaml").ShouldContain("- \"api.example.com\"", customMessage: "the host made up from its name");
    }

    [Fact]
    public async Task WithoutAnyHost_ThereIsNoHttpRoute_WhichWouldTakeEveryHost()
        => Files((await ServicesAsync("\"gateway\": { \"name\": \"public\" }"))[0]).ShouldBeEmpty();

    [Theory]
    [InlineData("\"gateway\": {}", "needs the name")]
    [InlineData("\"gateway\": { \"name\": \"public\" }, \"routes\": {}", "both on")]
    public async Task AGatewayThatCantWork_Stops(string settings, string why)
        => (await Should.ThrowAsync<InvalidOperationException>(() => ServicesAsync(settings))).Message.ShouldContain(why);

    private static string Status(string accepted, string resolved = "True", int seen = 2) => $$"""
        { "metadata": { "generation": 2 }, "status": { "parents": [ { "conditions": [
          { "type": "Accepted", "status": "{{accepted}}", "reason": "NotAllowedByListeners", "message": "no", "observedGeneration": {{seen}} },
          { "type": "ResolvedRefs", "status": "{{resolved}}", "reason": "BackendNotFound", "observedGeneration": {{seen}} } ] } ] } }
        """;

    [Fact]
    public void TheGatewaysAnswer_IsReadFromTheRoute()
    {
        KubernetesHttpRouteAdmission.Parse("{}").ShouldBeNull();
        KubernetesHttpRouteAdmission.Parse(Status("True")).ShouldBe("");
        KubernetesHttpRouteAdmission.Parse(Status("False")).ShouldBe("NotAllowedByListeners: no");
        KubernetesHttpRouteAdmission.Parse(Status("True", resolved: "False")).ShouldBe("BackendNotFound");
        KubernetesHttpRouteAdmission.Parse(Status("False", seen: 1)).ShouldBeNull("it is about the version before");
    }

    [Theory]
    [InlineData("False", "allowedRoutes.namespaces")]
    [InlineData("True", null)]
    public async Task ARefusedHttpRoute_FailsTheService(string accepted, string? why)
    {
        var web = (await ServicesAsync(Gateway))[0];
        var fake = new FakeProcessRunner().When(["get", KubernetesPruner.HttpRoutes, "web"], new ProcessResult(0, Status(accepted), ""));
        var kubectl = new KubectlRunner(new KubernetesTargetConfig(), NullLogger.Instance, fake);

        var refused = await KubernetesHttpRouteAdmission.CheckAsync(kubectl, web, NullLogger.Instance, (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken);

        if (why is null)
        {
            refused.ShouldBeNull();
        }
        else
        {
            refused.ShouldNotBeNull().ShouldContain("gateways/public refused the HTTPRoute shop-web/web");
            refused!.ShouldContain(why);
        }
    }

    [Fact]
    public async Task AnHttpRouteNoOneAnswersFor_IsWarnedAbout()
    {
        var web = (await ServicesAsync(Gateway))[0];
        var fake = new FakeProcessRunner().When(["get", KubernetesPruner.HttpRoutes, "web"], new ProcessResult(0, "{}", ""));
        using var loggers = new WarningLoggers();

        (await KubernetesHttpRouteAdmission.CheckAsync(new KubectlRunner(new KubernetesTargetConfig(), NullLogger.Instance, fake), web,
            loggers.CreateLogger("t"), (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken)).ShouldBeNull();

        loggers.Warnings.ShouldHaveSingleItem().ShouldContain("gateways/public exist?");
    }

    // ── Going back to an Ingress ──────────────────────────────────────────────

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)] // an account that may not list them never made one
    public async Task AnHttpRouteLeftFromAGateway_IsFound_WithoutNeedingTheRightToLook(bool allowed, int expected)
    {
        var web = (await ServicesAsync(Domain))[0];
        var fake = new FakeProcessRunner()
            .When(["get", KubernetesPruner.HttpRoutes], allowed
                ? new ProcessResult(0, """{ "items": [ { "kind": "HTTPRoute", "metadata": { "name": "web", "labels": { "app": "web" } } } ] }""", "")
                : new ProcessResult(1, "", "Error from server (Forbidden)"));

        var stale = await KubernetesPruner.FindAsync(new KubectlRunner(new KubernetesTargetConfig(), NullLogger.Instance, fake), web, [],
            new KubernetesTargetConfig(), TestContext.Current.CancellationToken);

        stale.Count.ShouldBe(expected);
    }

    // ── OpenShift Routes ──────────────────────────────────────────────────────

    [Fact]
    public async Task ARoute_HasOneHost_WithItsPath()
    {
        File((await ServicesAsync("\"routes\": {}", k8s => k8s.AddHost("example.com", "/shop")))[0], "route.yaml")
            .ShouldContain("  host: \"example.com\"\n  path: \"/shop\"\n");

        (await Should.ThrowAsync<InvalidOperationException>(() => ServicesAsync("\"routes\": {}", k8s => k8s.AddHost("a.com").AddHost("b.com"))))
            .Message.ShouldContain("an OpenShift Route has one");
    }

    // ── Helm ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AHelmChart_KeepsOwnHostsInTheTemplate()
    {
        var services = await ServicesAsync(Domain, k8s => k8s.AddHost("example.com").AddHost("www.example.com"));
        using var dir = new TempDir();
        foreach (var svc in services)
        {
            await new HelmChartWriter().WriteChartAsync(svc, dir.Path, ct: TestContext.Current.CancellationToken);
        }

        string Read(string service, string file) => System.IO.File.ReadAllText(Path.Combine(HelmChartWriter.ChartDirectory(dir.Path, service), file));
        Read("web", "values.yaml").ShouldNotContain("host:");
        Read("web", "templates/ingress.yaml").ShouldContain("- host: www.example.com");
        Read("web", "templates/ingress.yaml").ShouldContain(".Values.ingress.className");
        Read("api", "values.yaml").ShouldContain("host: \"api.example.com\"");
        Read("api", "templates/ingress.yaml").ShouldContain(".Values.ingress.host");
    }
}
