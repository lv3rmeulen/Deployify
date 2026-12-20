using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// A service's Secret is server-side applied: client-side apply kept a copy of every value in
/// kubectl's last-applied annotation, and never removed a key the service dropped.
/// </summary>
public sealed class KubernetesOwnedSecretTests
{
    private const string Key = "api-secrets";
    private const string Live = "shop-api/api-secrets";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProcessResult Ok(string stdout = "") => new(0, stdout, "");

    private static async Task<KubernetesServiceManifest> InlineServiceAsync()
    {
        var config = SecretManifests.Config(SecretBackendType.Inline);
        return (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");
    }

    // ── The Secret itself ─────────────────────────────────────────────────────

    [Fact]
    public async Task ANewSecret_IsAppliedServerSide_WithoutAPatch()
    {
        var cluster = new FakeCluster();
        var svc = await InlineServiceAsync();

        await KubernetesOwnedSecret.ApplyInlineAsync(cluster, svc, Ct);

        cluster.Patches.ShouldBeEmpty();
        var applied = cluster.Applied.ShouldHaveSingleItem().RootElement;
        applied.GetProperty("metadata").GetProperty("name").GetString().ShouldBe(Key);
        applied.TryGetProperty("stringData", out _).ShouldBeFalse();
        cluster.Secrets[Live]["ConnectionStrings__db"].Reveal().ShouldContain(SecretManifests.Secret);
    }

    [Fact]
    public async Task ASecretFromAClientSideApply_LosesItsAnnotationAndStaleKeys_InOnePatch()
    {
        var cluster = new FakeCluster();
        cluster.Secrets[Live] = new Dictionary<string, SensitiveValue>
        {
            ["ConnectionStrings__db"] = new("old"),
            ["Removed__Key"] = new("gone")
        };
        cluster.LastApplied.Add(Live);

        await KubernetesOwnedSecret.ApplyInlineAsync(cluster, await InlineServiceAsync(), Ct);

        var (secret, patch) = cluster.Patches.ShouldHaveSingleItem();
        secret.ShouldBe(Live);
        var body = JsonNode.Parse(patch)!;
        body["metadata"]!["annotations"]!.AsObject().ShouldContainKey(KubernetesOwnedSecret.LastAppliedAnnotation);
        body["data"]!.AsObject().Select(p => p.Key).ShouldBe(["Removed__Key"]);
        patch.ShouldNotContain("old", customMessage: "a patch removes keys; it never carries a value");
        cluster.Secrets[Live].Keys.ShouldBe(["ConnectionStrings__db"]);
        cluster.LastApplied.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUpToDateSecret_IsNotPatched_SoItsVersionStays()
    {
        var cluster = new FakeCluster();
        var svc = await InlineServiceAsync();
        await KubernetesOwnedSecret.ApplyInlineAsync(cluster, svc, Ct);
        var version = await cluster.GetResourceVersionAsync("secret", "shop-api", Key, Ct);

        await KubernetesOwnedSecret.ApplyInlineAsync(cluster, svc, Ct);

        cluster.Patches.ShouldBeEmpty();
        (await cluster.GetResourceVersionAsync("secret", "shop-api", Key, Ct)).ShouldBe(version);
    }

    [Fact]
    public async Task TheKubernetesSecretBackend_RemovesStaleKeysToo()
    {
        // Moving from Inline to KubernetesSecret keeps the Secret, its annotation and its old keys.
        var cluster = new FakeCluster();
        cluster.Secrets[Live] = new Dictionary<string, SensitiveValue> { ["ConnectionStrings__db"] = new("inline value") };
        cluster.LastApplied.Add(Live);
        var config = SecretManifests.Config(SecretBackendType.KubernetesSecret);
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            SecretManifests.Manifest(), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single(s => s.ServiceName == "api");
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance);

        (await target.SyncSecretsAsync(svc, config, cluster, Ct)).ShouldBeTrue("a removed key reaches the pods only when they restart");

        cluster.Secrets[Live].Keys.ShouldNotContain("ConnectionStrings__db");
        cluster.LastApplied.ShouldBeEmpty();
    }

    [Fact]
    public void Shape_ReadsKeysAndTheAnnotation_FromTheJson()
    {
        var shape = KubernetesSecretManifest.ReadShape(
            """{"metadata":{"annotations":{"kubectl.kubernetes.io/last-applied-configuration":"{...}"}},"data":{"a":"eA==","b":"eQ=="}}""");

        shape.Keys.ShouldBe(["a", "b"]);
        shape.HasLastApplied.ShouldBeTrue();
        KubernetesSecretManifest.ReadShape("""{"metadata":{}}""").ShouldBe(new KubernetesSecretShape([], false), new ShapeComparer());
    }

    private sealed class ShapeComparer : IEqualityComparer<KubernetesSecretShape>
    {
        public bool Equals(KubernetesSecretShape? x, KubernetesSecretShape? y)
            => x!.HasLastApplied == y!.HasLastApplied && x.Keys.SequenceEqual(y.Keys);

        public int GetHashCode(KubernetesSecretShape obj) => obj.HasLastApplied.GetHashCode();
    }

    // ── How it is applied ─────────────────────────────────────────────────────

    private static KubectlRunner Kubectl(FakeProcessRunner fake)
        => new(new KubernetesTargetConfig(), NullLogger.Instance, fake);

    private static string ServiceDir(TempDir dir)
    {
        var svcDir = Path.Combine(dir.Path, "api");
        Directory.CreateDirectory(svcDir);
        foreach (var file in new[] { "namespace.yaml", "secret.yaml", "deployment.yaml", "service.yaml" })
        {
            File.WriteAllText(Path.Combine(svcDir, file), "kind: X\n");
        }

        return svcDir;
    }

    [Fact]
    public async Task ApplyDirectory_WithTheSecretStep_LeavesSecretYamlOut_AndRunsTheStepAfterTheNamespace()
    {
        using var dir = new TempDir();
        var svcDir = ServiceDir(dir);
        var fake = new FakeProcessRunner();
        var order = new List<string>();
        fake.When(c => c.Args.Contains("apply"), c =>
        {
            order.Add(string.Join(" ", c.Args.Where(a => a.EndsWith(".yaml")).Select(Path.GetFileName)));
            return Ok();
        });

        var (ok, _) = await Kubectl(fake).ApplyDirectoryAsync(svcDir, Ct, _ => { order.Add("secret step"); return Task.CompletedTask; });

        ok.ShouldBeTrue();
        order.ShouldBe(["namespace.yaml", "secret step", "deployment.yaml service.yaml"]);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("-R"));
    }

    [Fact]
    public async Task ApplyDirectory_WithoutAStep_IsUnchanged()
    {
        using var dir = new TempDir();
        var svcDir = ServiceDir(dir);
        var fake = new FakeProcessRunner();

        await Kubectl(fake).ApplyDirectoryAsync(svcDir, Ct);

        fake.Calls.ShouldContain(c => c.Args.SequenceEqual(new[] { "apply", "-R", "-f", svcDir }));
    }

    [Fact]
    public async Task ApplyDirectory_ReportsAFailedStep_AndAppliesNothingElse()
    {
        using var dir = new TempDir();
        var svcDir = ServiceDir(dir);
        var fake = new FakeProcessRunner();

        var (ok, output) = await Kubectl(fake).ApplyDirectoryAsync(svcDir, Ct,
            _ => throw new InvalidOperationException("kubectl apply failed: forbidden"));

        ok.ShouldBeFalse();
        output.ShouldBe("kubectl apply failed: forbidden");
        fake.Calls.ShouldNotContain(c => c.Args.Any(a => a.EndsWith("deployment.yaml")));
    }

    [Fact]
    public async Task ApplyFiles_WithTheSecretStep_RunsItAfterTheNamespace()
    {
        using var dir = new TempDir();
        var svcDir = ServiceDir(dir);
        var fake = new FakeProcessRunner();
        var order = new List<string>();
        fake.When(c => c.Args.Contains("apply"), c => { order.Add(Path.GetFileName(c.Args[^1])); return Ok(); });

        await Kubectl(fake).ApplyFilesAsync(Directory.GetFiles(svcDir), Ct, _ => { order.Add("secret step"); return Task.CompletedTask; });

        order[0].ShouldBe("namespace.yaml");
        order[1].ShouldBe("secret step");
        order.ShouldNotContain("secret.yaml");
        order.Count.ShouldBe(4);
    }

    [Fact]
    public async Task ApplyService_SendsTheSecretOnStdin_NeverAsAFile()
    {
        using var dir = new TempDir();
        var svc = await InlineServiceAsync();
        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var fake = new FakeProcessRunner().When(["get", "deployment", "api"], Ok("""{"metadata":{"generation":1},"status":{"observedGeneration":1}}"""));
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

        var result = await target.ApplyServiceAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Inline), dir.Path, "api", Ct);

        result.Success.ShouldBeTrue(result.Error);
        var ssa = fake.Calls.Where(c => c.Args.Contains("--server-side") && c.Stdin!.Contains($"\"name\":\"{Key}\"")).ShouldHaveSingleItem();
        ssa.Sensitive.ShouldBeTrue("the Secret's JSON holds its values");
        fake.Calls.ShouldNotContain(c => c.Args.Any(a => a.EndsWith("secret.yaml")));
        var deployment = fake.Calls.FindIndex(c => c.Args.Any(a => a.EndsWith("deployment.yaml")));
        fake.Calls.IndexOf(ssa).ShouldBeLessThan(deployment, "the pods find their Secret when they start");
    }

    [Fact]
    public async Task TheApiFallback_AppliesTheSecretThroughTheApi_NotFromTheFile()
    {
        var handler = new SecretHandler();
        using var api = KubernetesApiClient.Create("https://kubernetes.default.svc", handler, NullLogger.Instance);
        handler.Live = """{"metadata":{"annotations":{"kubectl.kubernetes.io/last-applied-configuration":"{}"}},"data":{"Old":"eA=="}}""";

        await KubernetesOwnedSecret.ApplyInlineAsync(api, await InlineServiceAsync(), Ct);

        var patch = handler.Requests.Single(r => r.ContentType == "application/merge-patch+json");
        patch.Path.ShouldBe("/api/v1/namespaces/shop-api/secrets/api-secrets");
        JsonNode.Parse(patch.Body)!["data"]!["Old"].ShouldBeNull();
        handler.Requests.ShouldContain(r => r.ContentType == "application/apply-patch+yaml");
    }

    private sealed class SecretHandler : HttpMessageHandler
    {
        public string? Live { get; set; }

        public List<(HttpMethod Method, string Path, string? ContentType, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content?.Headers.ContentType?.MediaType, body));
            if (request.Method == HttpMethod.Get)
            {
                return Live is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Live) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"metadata":{"resourceVersion":"9"}}""") };
        }
    }

    // ── diff and plan ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Diff_NamesTheChangedKeys_WithoutTheirValues()
    {
        var cluster = new FakeCluster();
        cluster.Secrets[Live] = new Dictionary<string, SensitiveValue>
        {
            ["ConnectionStrings__db"] = new("Host=old;Password=Old-pw"),
            ["Removed__Key"] = new("gone-value")
        };
        cluster.LastApplied.Add(Live);

        var text = await KubernetesOwnedSecret.DescribeInlineChangeAsync(cluster, await InlineServiceAsync(), Ct);

        text.ShouldBe("""
            ~ Secret api-secrets: ConnectionStrings__db changed
            ~ Secret api-secrets: Removed__Key removed
            ~ Secret api-secrets: last-applied annotation removed
            """.ReplaceLineEndings("\n"));
        text!.ShouldNotContain(SecretManifests.Secret);
        text!.ShouldNotContain("Old-pw");
    }

    [Fact]
    public async Task Diff_OfAnUpToDateSecret_IsNull()
    {
        var cluster = new FakeCluster();
        var svc = await InlineServiceAsync();
        await KubernetesOwnedSecret.ApplyInlineAsync(cluster, svc, Ct);

        (await KubernetesOwnedSecret.DescribeInlineChangeAsync(cluster, svc, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Diff_LeavesSecretYamlOutOfKubectlDiff()
    {
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], Ok(KubernetesNamespaceList.Json(("shop-api", "api"), ("shop-pg", "pg"))));
        var target = new KubernetesDeploymentTarget(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };
        using var dir = new TempDir();

        var entries = await target.DiffAsync(SecretManifests.Manifest(), SecretManifests.Config(SecretBackendType.Inline), dir.Path, Ct);

        var diffs = fake.Calls.Where(c => c.Args.Contains("diff")).ToList();
        diffs.ShouldNotBeEmpty();
        diffs.ShouldAllBe(c => !c.Args.Any(a => a.EndsWith("secret.yaml")) && !c.Args.Contains("-R"));
        entries.Single(e => e.ServiceName == "api").NewValue!.ShouldContain("+ Secret api-secrets: created with ConnectionStrings__db");
    }
}
