using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>OpenShift is the Kubernetes target with Routes, restricted pods and a token login.</summary>
public sealed class OpenShiftDeploymentTargetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OpenShiftDeploymentTarget Target(FakeProcessRunner kubectl)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl);

    private static FakeProcessRunner NotOpenShift() => new FakeProcessRunner().When(
        ["get", "--raw", "/apis/route.openshift.io/v1"],
        new ProcessResult(1, "", "Error from server (NotFound): the server could not find the requested resource"));

    private static string? ArgAfter(ProcessSpec call, string flag)
    {
        var args = call.Args.ToList();
        var i = args.IndexOf(flag);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    [Fact]
    public void TheTargetId_IsBuiltIn()
    {
        DeploymentTargetType.Parse("openshift").ShouldBe(DeploymentTargetType.OpenShift);
        DeploymentTargetType.OpenShift.IsBuiltIn.ShouldBeTrue();
        DeploymentTargetType.OpenShift.Value.ShouldBe("OpenShift");
    }

    // ── Manifests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnExternalHttpService_GetsARoute_WithEdgeTls_AndAHostOpenShiftAssigns()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        File.Exists(dir.File("api", "ingress.yaml")).ShouldBeFalse();
        File.ReadAllText(dir.File("api", "route.yaml")).ReplaceLineEndings("\n").ShouldBe("""
            apiVersion: route.openshift.io/v1
            kind: Route
            metadata:
              name: api
              namespace: shop-api
              labels:
                app: api
                app.kubernetes.io/managed-by: deployify
            spec:
              to:
                kind: Service
                name: api
                weight: 100
              port:
                targetPort: http
              tls:
                termination: edge
                insecureEdgeTerminationPolicy: Redirect

            """.ReplaceLineEndings("\n"));
        File.Exists(dir.File("redis", "route.yaml")).ShouldBeFalse();
    }

    [Fact]
    public async Task ARouteBaseDomain_SetsTheHost_AndTheTlsSettingsAreUsed()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(new
        {
            routes = new { baseDomain = "apps.shop.example.com", termination = "Reencrypt", insecureEdgeTerminationPolicy = "none" }
        });

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.WithHttps(), config, dir.Path, Ct);

        var route = File.ReadAllText(dir.File("api", "route.yaml"));
        route.ShouldContain("host: \"api.apps.shop.example.com\"");
        route.ShouldContain("termination: reencrypt");
        route.ShouldContain("insecureEdgeTerminationPolicy: None");
    }

    [Fact]
    public async Task NoneTermination_IsPlainHttp()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.Manifest(), Fixtures.Config(new { routes = new { termination = "none" } }), dir.Path, Ct);

        File.ReadAllText(dir.File("api", "route.yaml")).ShouldNotContain("tls:");
    }

    [Fact]
    public async Task EdgeTermination_GoesToThePlainHttpPort_WithNoCertificate()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.WithHttps(), Fixtures.Config(), dir.Path, Ct);

        File.ReadAllText(dir.File("api", "route.yaml")).ShouldContain("targetPort: http\n");
        File.ReadAllText(dir.File("api", "service.yaml")).ShouldNotContain("serving-cert");
        File.ReadAllText(dir.File("api", "deployment.yaml")).ShouldNotContain("HTTPS_PORTS");
    }

    [Fact]
    public async Task Reencrypt_GivesAProjectTheServiceCasCertificate_AndServesHttpsWithIt()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.WithHttps(), Fixtures.Config(new { routes = new { termination = "reencrypt" } }), dir.Path, Ct);

        var route = File.ReadAllText(dir.File("api", "route.yaml"));
        route.ShouldContain("targetPort: https\n");
        route.ShouldContain("termination: reencrypt");
        File.ReadAllText(dir.File("api", "service.yaml"))
            .ShouldContain("service.beta.openshift.io/serving-cert-secret-name: \"api-tls\"");
        var deployment = File.ReadAllText(dir.File("api", "deployment.yaml"));
        deployment.ShouldContain("secretName: api-tls");
        deployment.ShouldContain("mountPath: /var/run/secrets/deployify/tls");
        var config = File.ReadAllText(dir.File("api", "configmap.yaml"));
        config.ShouldContain("HTTP_PORTS: \"8081\"");
        config.ShouldContain("HTTPS_PORTS: \"8082\"");
        config.ShouldContain("ASPNETCORE_Kestrel__Certificates__Default__Path: \"/var/run/secrets/deployify/tls/tls.crt\"");
        config.ShouldContain("ASPNETCORE_Kestrel__Certificates__Default__KeyPath: \"/var/run/secrets/deployify/tls/tls.key\"");
    }

    [Fact]
    public async Task Reencrypt_GivesAContainerTheCertificate_ButLeavesItsSettingsAlone()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.WithHttps(), Fixtures.Config(new { routes = new { termination = "reencrypt" } }), dir.Path, Ct);

        File.ReadAllText(dir.File("web", "route.yaml")).ShouldContain("targetPort: https\n");
        File.ReadAllText(dir.File("web", "deployment.yaml")).ShouldContain("mountPath: /var/run/secrets/deployify/tls");
        File.ReadAllText(dir.File("web", "deployment.yaml")).ShouldNotContain("Kestrel");
        (File.Exists(dir.File("web", "configmap.yaml")) ? File.ReadAllText(dir.File("web", "configmap.yaml")) : "")
            .ShouldNotContain("HTTPS_PORTS");
    }

    [Fact]
    public async Task Passthrough_GoesToAContainersHttpsPort_WithNoCertificateOfOpenShifts()
    {
        using var dir = new TempDir();
        var manifest = Fixtures.WithHttps();
        manifest.Resources.Remove("api");

        await Target(new FakeProcessRunner()).GenerateAsync(
            manifest, Fixtures.Config(new { routes = new { termination = "passthrough" } }), dir.Path, Ct);

        File.ReadAllText(dir.File("web", "route.yaml")).ShouldContain("targetPort: https\n");
        File.ReadAllText(dir.File("web", "service.yaml")).ShouldNotContain("serving-cert");
        File.ReadAllText(dir.File("web", "deployment.yaml")).ShouldNotContain("/var/run/secrets/deployify/tls");
    }

    [Fact]
    public async Task Passthrough_ToAProject_IsRefused_SinceNothingThereServesTlsForTheRoutesHost()
    {
        using var dir = new TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.WithHttps(), Fixtures.Config(new { routes = new { termination = "passthrough" } }), dir.Path, Ct));

        ex.Message.ShouldContain("'api' is a project");
        ex.Message.ShouldContain("'reencrypt'");
    }

    [Theory]
    [InlineData("passthrough")]
    [InlineData("reencrypt")]
    public async Task TlsToThePod_WithoutAnHttpsEndpoint_IsRefused(string termination)
    {
        using var dir = new TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.Manifest(), Fixtures.Config(new { routes = new { termination } }), dir.Path, Ct));

        ex.Message.ShouldContain("'api' has no https endpoint");
    }

    [Fact]
    public async Task OneProjectForEveryService_NeedsNoNamespaceOfItsOwn()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(kubernetes: new { namespacePrefix = "shop", @namespace = "shop-staging" });

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        File.Exists(dir.File("api", "namespace.yaml")).ShouldBeFalse();
        File.ReadAllText(dir.File("api", "route.yaml")).ShouldContain("namespace: shop-staging\n");
        File.ReadAllText(dir.File("redis", "deployment.yaml")).ShouldContain("namespace: shop-staging\n");
        // OpenShift makes the host up from the project: api-shop-staging.apps.<cluster>.
        (await Target(new FakeProcessRunner()).ExplainAsync(Fixtures.Manifest(), config, Ct))
            .Single(s => s.Name == "api").AdditionalInfo["namespace"].ShouldBe("shop-staging");
    }

    [Fact]
    public async Task AHostOpenShiftWouldRefuse_StopsGenerate_NotTheRouter()
    {
        using var dir = new TempDir();
        var prefix = "team-" + new string('x', 52); // api-{prefix}-api is 65 characters; the namespace, 61, still fits
        var config = Fixtures.Config(kubernetes: new { namespacePrefix = prefix });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct));

        ex.Message.ShouldContain($"api-{prefix}-api.<apps domain>");
        ex.Message.ShouldContain("whose first part is 65 characters");
        // redis gets no Route, so its own long host isn't one.
        ex.Message.ShouldNotContain("'redis'");
    }

    [Fact]
    public async Task AnUnknownTermination_SaysWhatIsValid()
    {
        using var dir = new TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.Manifest(), Fixtures.Config(new { routes = new { termination = "tls" } }), dir.Path, Ct));

        ex.Message.ShouldContain("edge, passthrough, reencrypt, none");
    }

    [Fact]
    public async Task WithRoutesOff_TheKubernetesIngressSettingsApply()
    {
        using var dir = new TempDir();
        var config = Fixtures.Config(
            new { routes = new { enabled = false } },
            new { namespacePrefix = "shop", ingressBaseDomain = "example.com", ingressClassName = "openshift-default" });

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        File.Exists(dir.File("api", "route.yaml")).ShouldBeFalse();
        File.ReadAllText(dir.File("api", "ingress.yaml")).ShouldContain("openshift-default");
    }

    [Fact]
    public async Task Pods_CarryTheRestrictedSecurityContext_WithoutAFixedUser()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        foreach (var service in new[] { "api", "redis" })
        {
            var deployment = File.ReadAllText(dir.File(service, "deployment.yaml")).ReplaceLineEndings("\n");
            deployment.ShouldContain(
                "          securityContext:\n" +
                "            allowPrivilegeEscalation: false\n" +
                "            capabilities:\n" +
                "              drop:\n" +
                "                - ALL\n");
            deployment.ShouldContain(
                "      securityContext:\n" +
                "        runAsNonRoot: true\n" +
                "        seccompProfile:\n" +
                "          type: RuntimeDefault\n");
            deployment.ShouldNotContain("runAsUser");
        }
    }

    [Fact]
    public async Task AContainerOnAPortBelow1024_MayBindIt_AsTheNonRootUserItRunsAs()
    {
        using var dir = new TempDir();
        var manifest = Fixtures.Manifest();
        manifest.Resources["web"] = new AspireResource
        {
            Type = "container.v0",
            Image = "docker.io/library/nginx:1.27",
            Bindings = new System.Collections.Generic.Dictionary<string, AspireBinding>
            {
                ["http"] = new() { ContainerPort = 80, Protocol = "http", IsExternal = true },
                ["https"] = new() { ContainerPort = 443, Protocol = "http" }
            }
        };
        var target = Target(new FakeProcessRunner());

        await target.GenerateAsync(manifest, Fixtures.Config(), dir.Path, Ct);

        // The lowest of its ports: a non-root process can't bind below 1024 otherwise, capability or not.
        File.ReadAllText(dir.File("web", "deployment.yaml")).ReplaceLineEndings("\n").ShouldContain(
            "        sysctls:\n" +
            "          - name: net.ipv4.ip_unprivileged_port_start\n" +
            "            value: \"80\"\n");
        File.ReadAllText(dir.File("redis", "deployment.yaml")).ShouldNotContain("sysctls");
        File.ReadAllText(dir.File("api", "deployment.yaml")).ShouldNotContain("sysctls");
        (await target.ExplainAsync(manifest, Fixtures.Config(), Ct)).Single(e => e.Name == "web")
            .AdditionalInfo["pod security"].ShouldContain("ports from 80 unprivileged");

        using var off = new TempDir();
        await target.GenerateAsync(manifest, Fixtures.Config(new { restrictedPodSecurity = false }), off.Path, Ct);
        File.ReadAllText(off.File("web", "deployment.yaml")).ShouldNotContain("sysctls");
    }

    [Fact]
    public async Task RestrictedPodSecurity_CanBeTurnedOff()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(
            Fixtures.Manifest(), Fixtures.Config(new { restrictedPodSecurity = false }), dir.Path, Ct);

        File.ReadAllText(dir.File("api", "deployment.yaml")).ShouldNotContain("securityContext");
    }

    [Fact]
    public async Task Generate_AndExplain_NeedNoCluster()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var target = Target(kubectl);
        var config = Fixtures.TokenConfig(dir.File("k.kubeconfig"));

        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        var explained = await target.ExplainAsync(Fixtures.Manifest(), config, Ct);

        kubectl.Calls.ShouldBeEmpty();
        File.Exists(dir.File("k.kubeconfig")).ShouldBeFalse();
        var api = explained.Single(s => s.Name == "api");
        api.AdditionalInfo["route"].ShouldBe("host assigned by OpenShift");
        api.AdditionalInfo["pod security"].ShouldBe("restricted");
        explained.Single(s => s.Name == "redis").AdditionalInfo.ShouldNotContainKey("route");
    }

    // ── Logging in ────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithAServerAndToken_KubectlUsesAKubeconfigOfItsOwn()
    {
        using var dir = new TempDir();
        var kubeconfig = dir.File("kube", "ocp.kubeconfig");
        var kubectl = new FakeProcessRunner();
        var target = Target(kubectl);
        var config = Fixtures.TokenConfig(kubeconfig);
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        results.ShouldAllBe(r => r.Success);
        var text = File.ReadAllText(kubeconfig);
        text.ShouldContain("server: \"https://api.ocp.example.com:6443\"");
        text.ShouldContain("token: \"sha256~secret\"");
        text.ShouldContain("current-context: deployify-openshift");
        var applies = kubectl.Calls.Where(c => c.FileName == "kubectl" && c.Args.Contains("apply")).ToList();
        applies.ShouldNotBeEmpty();
        applies.ShouldAllBe(c => ArgAfter(c, "--kubeconfig") == kubeconfig && ArgAfter(c, "--context") == "deployify-openshift");
    }

    [Fact]
    public async Task TheKubeconfig_IsReadableByItsOwnerOnly()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).ConnectAsync(Fixtures.TokenConfig(dir.File("k.kubeconfig")), Ct);

        File.GetUnixFileMode(dir.File("k.kubeconfig")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public async Task ACertificateAuthority_OrSkippingVerification_GoesInTheKubeconfig()
    {
        using var dir = new TempDir();
        var target = Target(new FakeProcessRunner());

        await target.ConnectAsync(Fixtures.Config(new
        {
            server = "https://api.a:6443", token = "t", kubeconfigPath = dir.File("a"), certificateAuthority = dir.File("ca.pem")
        }), Ct);
        await target.ConnectAsync(Fixtures.Config(new
        {
            server = "https://api.b:6443", token = "t", kubeconfigPath = dir.File("b"), insecureSkipTlsVerify = true
        }), Ct);

        File.ReadAllText(dir.File("a")).ShouldContain($"certificate-authority: {JsonSerializer.Serialize(dir.File("ca.pem"))}");
        File.ReadAllText(dir.File("b")).ShouldContain("insecure-skip-tls-verify: true");
    }

    [Fact]
    public async Task EnvironmentsOnOneServer_WithDifferentTokens_EachRunWithTheirOwn()
    {
        // A server of this run's own, so the default kubeconfig files it writes are no one else's.
        var server = $"https://api.{Guid.NewGuid():N}.example.com:6443";
        var staging = Fixtures.Config(new { server, token = "staging-token" }, new { namespacePrefix = "staging" });
        var prod = Fixtures.Config(new { server, token = "prod-token" }, new { namespacePrefix = "prod" });
        using var target = Target(new FakeProcessRunner());

        // As drift or env expire would, one environment after another in one process.
        var stagingPath = KubeconfigOf(await target.ConnectAsync(staging, Ct));
        var prodPath = KubeconfigOf(await target.ConnectAsync(prod, Ct));
        var stagingAgain = KubeconfigOf(await target.ConnectAsync(staging, Ct));

        prodPath.ShouldNotBe(stagingPath);
        stagingAgain.ShouldBe(stagingPath);
        File.ReadAllText(stagingPath).ShouldContain("token: \"staging-token\"");
        File.ReadAllText(prodPath).ShouldContain("token: \"prod-token\"");
    }

    [Fact]
    public async Task WhenTheRunEnds_ItsKubeconfigIsDeleted_ButNotOneAtAKubeconfigPath()
    {
        using var dir = new TempDir();
        var server = $"https://api.{Guid.NewGuid():N}.example.com:6443";
        var target = Target(new FakeProcessRunner());
        var ownPath = KubeconfigOf(await target.ConnectAsync(Fixtures.Config(new { server, token = "t" }), Ct));
        var userPath = KubeconfigOf(await target.ConnectAsync(Fixtures.TokenConfig(dir.File("mine.kubeconfig")), Ct));
        File.Exists(ownPath).ShouldBeTrue();

        target.Dispose();

        File.Exists(ownPath).ShouldBeFalse();
        File.Exists(userPath).ShouldBeTrue();
    }

    [Fact]
    public async Task AKubeconfigTwoTargetsUse_IsDeletedWhenTheLastIsDone()
    {
        var config = Fixtures.Config(new { server = $"https://api.{Guid.NewGuid():N}.example.com:6443", token = "t" });
        var first = Target(new FakeProcessRunner());
        var second = Target(new FakeProcessRunner());
        var path = KubeconfigOf(await first.ConnectAsync(config, Ct));
        KubeconfigOf(await second.ConnectAsync(config, Ct)).ShouldBe(path);

        first.Dispose();
        File.Exists(path).ShouldBeTrue();
        second.Dispose();

        File.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task AfterDispose_ConnectingAgain_WritesTheKubeconfigAgain()
    {
        var config = Fixtures.Config(new { server = $"https://api.{Guid.NewGuid():N}.example.com:6443", token = "t" });
        using var target = Target(new FakeProcessRunner());
        await target.ConnectAsync(config, Ct);
        target.Dispose();

        var path = KubeconfigOf(await target.ConnectAsync(config, Ct));

        File.Exists(path).ShouldBeTrue();
    }

    [Fact]
    public void TheSweep_DeletesWhatEndedRunsLeft_AndKeepsWhatRunningOnesUse()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        string Write(string name, TimeSpan age)
        {
            var path = dir.File(name);
            File.WriteAllText(path, "token: x");
            File.SetLastWriteTimeUtc(path, now - age);
            return path;
        }

        var ended = Write("api.a_6443-0123456789abcdef-111.kubeconfig", TimeSpan.FromMinutes(5));
        var running = Write("api.a_6443-0123456789abcdef-222.kubeconfig", TimeSpan.FromMinutes(5));
        var reusedId = Write("api.a_6443-0123456789abcdef-333.kubeconfig", TimeSpan.FromMinutes(5));
        var mine = Write($"api.a_6443-0123456789abcdef-{Environment.ProcessId}.kubeconfig", TimeSpan.FromDays(3));
        var oldUnowned = Write("api.a_6443.kubeconfig", TimeSpan.FromDays(2));
        var newUnowned = Write("api.b_6443-0123456789abcdef.kubeconfig", TimeSpan.FromHours(1));
        var oldTemp = Write(".api.a_6443.kubeconfig.0f0f.tmp", TimeSpan.FromHours(2));
        var newTemp = Write(".api.a_6443.kubeconfig.1e1e.tmp", TimeSpan.FromMinutes(1));
        var other = Write("notes.txt", TimeSpan.FromDays(30));

        var deleted = Deployify.Target.Kubernetes.KubeconfigFiles.Sweep(dir.Path, now, pid => pid switch
        {
            222 => now - TimeSpan.FromHours(1),
            333 => now - TimeSpan.FromMinutes(1),
            _ => null
        });

        deleted.ShouldBe([ended, reusedId, oldUnowned, oldTemp], ignoreOrder: true);
        new[] { running, mine, newUnowned, newTemp, other }.ShouldAllBe(f => File.Exists(f));
    }

    [Fact]
    public async Task EnvironmentsWithDifferentTokens_CantShareAKubeconfigPath()
    {
        using var dir = new TempDir();
        var path = dir.File("shared.kubeconfig");
        var staging = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "staging-token", kubeconfigPath = path });
        var prod = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "prod-token", kubeconfigPath = path });
        var target = Target(new FakeProcessRunner());
        await target.ConnectAsync(staging, Ct);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => target.ConnectAsync(prod, Ct));

        ex.Message.ShouldContain("kubeconfigPath");
        ex.Message.ShouldNotContain("prod-token");
        File.ReadAllText(path).ShouldContain("token: \"staging-token\"");
        KubeconfigOf(await target.ConnectAsync(staging, Ct)).ShouldBe(path);
    }

    [Fact]
    public async Task WithoutKubectl_ATokenLogin_IsRefused_RatherThanDeployWithThePodsServiceAccount()
    {
        // In a pod without kubectl (a Tekton step, say), the Kubernetes target's API fallback would
        // use the pod's own service account and cluster. The token login only reaches kubectl, through
        // the kubeconfig and context it writes, so the fallback must see those and refuse.
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        kubectl.Missing.Add("kubectl");
        using var target = Target(kubectl);
        var config = Fixtures.TokenConfig(dir.File("k.kubeconfig"));
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        var (pinged, pingError) = await target.PingAsync(config, Ct);

        results.ShouldNotBeEmpty();
        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("kubernetes.context"));
        pinged.ShouldBeFalse();
        pingError.ShouldNotBeNull().ShouldContain("kubernetes.context");
    }

    private static string KubeconfigOf(EnvironmentConfig connected)
        => Kubernetes.KubernetesDeploymentTarget.GetConfig(connected).KubeConfigPath!;

    [Fact]
    public async Task Validate_WithALoginThatCantWork_Fails_AndSaysWhy_ButStillWritesTheArtifacts()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var config = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "env:DEPLOYIFY_TEST_UNSET_TOKEN" });

        var results = await Target(kubectl).ValidateAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        // One result for the cluster: no file is called valid when none was checked.
        var cluster = results.ShouldHaveSingleItem();
        cluster.IsValid.ShouldBeFalse();
        cluster.ArtifactName.ShouldBe(OpenShiftDeploymentTarget.ClusterArtifact);
        cluster.Errors.ShouldHaveSingleItem().ShouldStartWith("Couldn't validate against the cluster:");
        cluster.Errors[0].ShouldContain("OPENSHIFT_TOKEN");
        File.Exists(dir.File("api", "route.yaml")).ShouldBeTrue();
        kubectl.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Validate_AgainstAClusterThatIsntOpenShift_Fails()
    {
        using var dir = new TempDir();

        var results = await Target(NotOpenShift()).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldHaveSingleItem().Errors.ShouldHaveSingleItem().ShouldContain("isn't an OpenShift cluster");
    }

    [Fact]
    public async Task Validate_AgainstAWorkingCluster_ChecksEveryFile()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();

        var results = await Target(kubectl).ValidateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, Ct);

        results.ShouldNotBeEmpty();
        results.ShouldAllBe(r => r.IsValid && r.ArtifactName != OpenShiftDeploymentTarget.ClusterArtifact);
        results.ShouldContain(r => r.ArtifactName.EndsWith("route.yaml"));
        kubectl.Calls.ShouldContain(c => c.Args.Contains("--dry-run=server") || c.Args.Contains("--dry-run=client"));
    }

    [Fact]
    public async Task AServerWithoutAToken_FailsEveryService_WithWhatToSet()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var target = Target(kubectl);
        var config = Fixtures.Config(new { server = "https://api.ocp.example.com:6443", token = "env:DEPLOYIFY_TEST_UNSET_TOKEN" });
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        results.Select(r => r.ServiceName).ShouldBe(["api", "redis"], ignoreOrder: true);
        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("OPENSHIFT_TOKEN"));
        kubectl.Calls.ShouldNotContain(c => c.Args.Contains("apply"));
    }

    [Fact]
    public async Task WithoutAServer_TheConfiguredKubeconfigAndContextAreUsedAsTheyAre()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var target = Target(kubectl);
        var config = Fixtures.Config(kubernetes: new { namespacePrefix = "shop", kubeConfigPath = dir.File("oc-login"), context = "shop/api-ocp:6443/dev" });
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var apply = kubectl.Calls.First(c => c.Args.Contains("apply"));
        ArgAfter(apply, "--kubeconfig").ShouldBe(dir.File("oc-login"));
        ArgAfter(apply, "--context").ShouldBe("shop/api-ocp:6443/dev");
    }

    [Fact]
    public async Task TheStateConfig_IsLeftAlone()
    {
        using var dir = new TempDir();
        var config = Fixtures.TokenConfig(dir.File("k.kubeconfig"));
        var before = JsonSerializer.Serialize(config.TargetConfig["kubernetes"]);

        var effective = await Target(new FakeProcessRunner()).ConnectAsync(config, Ct);

        JsonSerializer.Serialize(config.TargetConfig["kubernetes"]).ShouldBe(before);
        var kubernetes = Kubernetes.KubernetesDeploymentTarget.GetConfig(effective);
        kubernetes.KubeConfigPath.ShouldBe(dir.File("k.kubeconfig"));
        kubernetes.NamespacePrefix.ShouldBe("shop");
        kubernetes.Routes.ShouldNotBeNull();
        kubernetes.RestrictedPodSecurity.ShouldBe(true);
        effective.Secrets.ShouldBeSameAs(config.Secrets);
    }

    [Fact]
    public void TheDefaultKubeconfigPath_IsPerServerAndToken_AndSafeAsAFileName()
    {
        const string server = "https://api.ocp.example.com:6443/";
        var tokenA = OpenShiftKubeconfig.Render(server, "token-a", null, false);
        var tokenB = OpenShiftKubeconfig.Render(server, "token-b", null, false);

        var path = OpenShiftKubeconfig.DefaultPath(server, tokenA);

        Path.GetFileName(path).ShouldBe($"api.ocp.example.com_6443-{OpenShiftKubeconfig.Fingerprint(tokenA)}-{Environment.ProcessId}.kubeconfig");
        path.ShouldContain(Path.Combine("deployify", "openshift"));
        OpenShiftKubeconfig.DefaultPath(server, tokenA).ShouldBe(path);
        OpenShiftKubeconfig.DefaultPath(server, tokenB).ShouldNotBe(path);
        OpenShiftKubeconfig.DefaultPath(server, OpenShiftKubeconfig.Render(server, "token-a", null, true)).ShouldNotBe(path);
    }

    [Fact]
    public void ALiteralToken_IsFlaggedInTheStateFile()
    {
        var state = new DeployifyStateFile { Environments = { ["prod"] = Fixtures.TokenConfig("k") } };

        StateFileSecrets.FindLiteral(state).ShouldContain("prod.openshift.token");
    }

    // ── Is it OpenShift? ──────────────────────────────────────────────────────

    [Fact]
    public async Task AClusterWithoutRoutes_IsRefused_BeforeAnythingIsApplied()
    {
        using var dir = new TempDir();
        var kubectl = NotOpenShift();
        var target = Target(kubectl);
        var config = Fixtures.Config();
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        var ping = await target.PingAsync(config, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("isn't an OpenShift cluster"));
        kubectl.Calls.ShouldNotContain(c => c.Args.Contains("apply"));
        ping.Ok.ShouldBeFalse();
        ping.Error!.ShouldContain("kubernetes target");
    }

    [Fact]
    public async Task WithRoutesOff_AnyClusterWillDo()
    {
        using var dir = new TempDir();
        var kubectl = NotOpenShift();
        var target = Target(kubectl);
        var config = Fixtures.Config(new { routes = new { enabled = false } });
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        results.ShouldAllBe(r => r.Success);
        // Routes aren't asked about; other APIs may be (the pruner asks whether SecretProviderClasses exist).
        kubectl.Calls.ShouldNotContain(c => c.Args.Contains("--raw") && c.Args.Any(a => a.Contains("route.openshift.io")));
    }

    [Fact]
    public async Task TheRouteApi_IsCheckedOncePerRun()
    {
        using var dir = new TempDir();
        var kubectl = new FakeProcessRunner();
        var target = Target(kubectl);
        var config = Fixtures.Config();

        await target.PlanAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        await target.ListManagedAsync(config, Ct);

        kubectl.Calls.Count(c => c.Args.Contains("/apis/route.openshift.io/v1")).ShouldBe(1);
    }

    [Fact]
    public async Task WithoutKubectl_InAPod_AClusterWithoutRoutes_IsStillRefused_BeforeAnythingIsApplied()
    {
        using var dir = new TempDir();
        var api = new DiscoveryHandler(HttpStatusCode.NotFound);
        var target = WithoutKubectl(api);
        var config = Fixtures.Config();
        await target.GenerateAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), config, dir.File("out"), Ct);
        var ping = await target.PingAsync(config, Ct);

        results.ShouldNotBeEmpty();
        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("isn't an OpenShift cluster"));
        ping.Ok.ShouldBeFalse();
        ping.Error!.ShouldContain("kubernetes target");
        // Only discovery: the refusal came before the Kubernetes target applied anything.
        api.Paths.ShouldAllBe(p => p == "/apis/route.openshift.io/v1");
    }

    [Fact]
    public async Task WithoutKubectl_InAPod_TheRouteApi_IsAskedOnce()
    {
        var api = new DiscoveryHandler(HttpStatusCode.OK);
        var target = WithoutKubectl(api);

        await target.ConnectAsync(Fixtures.Config(), Ct);
        await target.ConnectAsync(Fixtures.Config(), Ct);

        api.Paths.ShouldBe(["/apis/route.openshift.io/v1"]);
    }

    /// <summary>A target in a pod without kubectl, whose Kubernetes API answers through <paramref name="api"/>.</summary>
    private static OpenShiftDeploymentTarget WithoutKubectl(DiscoveryHandler api)
    {
        var kubectl = new FakeProcessRunner();
        kubectl.Missing.Add("kubectl");
        return new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, kubectl)
        {
            ApiClients = (_, _) => Task.FromResult(
                Kubernetes.KubernetesApiClient.Create("https://kubernetes.default.svc", api, NullLogger.Instance))
        };
    }

    /// <summary>Answers every request with one status, and records the paths asked for.</summary>
    private sealed class DiscoveryHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _paths = new();

        public string[] Paths => [.. _paths];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _paths.Enqueue(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
        }
    }

    [Fact]
    public async Task AnUnreachableCluster_IsReportedByKubectl_NotAsMissingRoutes()
    {
        var kubectl = new FakeProcessRunner()
            .When(["get", "--raw"], new ProcessResult(1, "", "Unable to connect to the server: dial tcp: i/o timeout"))
            .When(["cluster-info"], new ProcessResult(1, "", "Unable to connect to the server: dial tcp: i/o timeout"));

        var ping = await Target(kubectl).PingAsync(Fixtures.Config(), Ct);

        ping.Ok.ShouldBeFalse();
        ping.Error!.ShouldContain("Unable to connect");
    }
}
