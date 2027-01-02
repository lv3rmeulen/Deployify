using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

/// <summary>One chart per service: the Kubernetes target's manifests, with the overridable fields in values.yaml.</summary>
public sealed class HelmChartWriterTests
{
    private static HelmDeploymentTarget Target(FakeProcessRunner? fake = null)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake ?? new FakeProcessRunner());

    private static async Task<TempDir> GenerateAsync(EnvironmentConfig? config = null, AspireManifest? manifest = null)
    {
        var dir = new TempDir();
        await Target().GenerateAsync(manifest ?? Fixtures.Manifest(), config ?? Fixtures.Config(), dir.Path,
            TestContext.Current.CancellationToken);
        return dir;
    }

    [Fact]
    public async Task Generate_WritesAChartPerService_WithoutTheNamespace()
    {
        using var dir = await GenerateAsync();

        foreach (var service in new[] { "api", "worker", "redis" })
        {
            File.Exists(dir.File("helm", service, "Chart.yaml")).ShouldBeTrue();
            File.Exists(dir.File("helm", service, "values.yaml")).ShouldBeTrue();
            File.Exists(dir.File("helm", service, "templates", "deployment.yaml")).ShouldBeTrue();
            // Helm keeps its release record in the namespace, so it has to exist before the chart.
            File.Exists(dir.File("helm", service, "templates", "namespace.yaml")).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task TheChart_KeepsThePodsImagePullSecrets()
    {
        var config = Fixtures.Config();
        config.TargetConfig["kubernetes"] = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            namespacePrefix = "test",
            imagePullSecrets = new[] { "ghcr" },
            registryCredentials = new { username = "robot", password = "env:REG_PW" }
        });
        using var dir = await GenerateAsync(config);

        var template = File.ReadAllText(dir.File("helm", "api", "templates", "deployment.yaml"));

        template.ShouldContain("imagePullSecrets:");
        template.ShouldContain("- name: \"ghcr\"");
        template.ShouldContain("- name: \"deployify-registry\"");
        template.ShouldNotContain("robot");
    }

    [Fact]
    public async Task TheChart_HasTheAppHostsProbes()
    {
        var manifest = Fixtures.Manifest();
        var api = manifest.Resources["api"];
        api.Annotations = new()
        {
            [TargetSettings.Annotation(ResourceProbe.ManifestKey)] = System.Text.Json.JsonSerializer.Serialize(
                new[] { new ResourceProbe("readiness", api.Bindings!.Keys.First(), "/ready") }, ResourceProbe.JsonOptions)
        };
        using var dir = await GenerateAsync(manifest: manifest);

        File.ReadAllText(dir.File("helm", "api", "templates", "deployment.yaml")).ShouldContain("path: \"/ready\"");
    }

    [Fact]
    public async Task Generate_ContactsNothing()
    {
        var fake = new FakeProcessRunner();
        using var dir = new TempDir();

        await Target(fake).GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, TestContext.Current.CancellationToken);

        fake.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ChartYaml_NamesTheService_AndCarriesTheImageTagAsAppVersion()
    {
        using var dir = await GenerateAsync(Fixtures.Config(helm: new { chartVersion = "1.2.3" }));

        var chart = dir.Read("helm", "api", "Chart.yaml");
        chart.ShouldContain("apiVersion: v2");
        chart.ShouldContain("name: api");
        chart.ShouldContain("version: \"1.2.3\"");
        chart.ShouldContain("appVersion: \"v1.0.0\"");
    }

    private static string ChartVersionOf(TempDir dir, string service)
        => System.Text.RegularExpressions.Regex.Match(dir.Read("helm", service, "Chart.yaml"), "(?m)^version: \"(.*)\"").Groups[1].Value;

    private static EnvironmentConfig FromContent(string chartVersion = "1.2.3")
        => Fixtures.Config(helm: new { chartVersion, chartVersionFromContent = true });

    [Fact]
    public async Task ChartVersionFromContent_AddsAHashOfTheChart_AsBuildMetadata()
    {
        using var dir = await GenerateAsync(FromContent());
        using var again = await GenerateAsync(FromContent());

        ChartVersionOf(dir, "api").ShouldMatch("^1\\.2\\.3\\+[0-9a-f]{12}$");
        ChartVersionOf(again, "api").ShouldBe(ChartVersionOf(dir, "api"));
        ChartVersionOf(dir, "redis").ShouldNotBe(ChartVersionOf(dir, "api"));
    }

    [Fact]
    public async Task ChartVersionFromContent_ChangesWithTheChart()
    {
        using var before = await GenerateAsync(FromContent());
        var manifest = Fixtures.Manifest();
        manifest.Resources["api"].Env!["ASPNETCORE_ENVIRONMENT"] = "Staging";
        using var after = await GenerateAsync(FromContent(), manifest);

        ChartVersionOf(after, "api").ShouldNotBe(ChartVersionOf(before, "api"));
        ChartVersionOf(after, "redis").ShouldBe(ChartVersionOf(before, "redis"));
    }

    [Fact]
    public async Task ChartVersionFromContent_KeepsBuildMetadataThatIsThere()
    {
        using var dir = await GenerateAsync(FromContent("1.2.3+ci"));

        ChartVersionOf(dir, "api").ShouldMatch("^1\\.2\\.3\\+ci\\.[0-9a-f]{12}$");
    }

    [Fact]
    public async Task ChartVersionFromContent_IsNotAHashOfTheSecret()
    {
        // helm list shows the version to anyone who can list releases.
        using var before = await GenerateAsync(FromContent(), Fixtures.ManifestWithSecret());
        var config = FromContent();
        config.Parameters["pg-password"] = "another-pw";
        using var after = await GenerateAsync(config, Fixtures.ManifestWithSecret());

        after.Read("helm", "pg", "templates", "secret.yaml").ShouldNotBe(before.Read("helm", "pg", "templates", "secret.yaml"));
        ChartVersionOf(after, "pg").ShouldBe(ChartVersionOf(before, "pg"));
    }

    [Fact]
    public async Task ByDefault_TheChartVersionIsChartVersion_Alone()
    {
        using var dir = await GenerateAsync(Fixtures.Config(helm: new { chartVersion = "1.2.3" }));

        ChartVersionOf(dir, "api").ShouldBe("1.2.3");
    }

    [Fact]
    public async Task Values_HoldTheImageReplicasAndResources()
    {
        using var dir = await GenerateAsync();

        var values = dir.Read("helm", "api", "values.yaml");
        values.ShouldContain("replicaCount: 2");
        values.ShouldContain("repository: \"registry.example.com/myapp/api\"");
        values.ShouldContain("tag: \"v1.0.0\"");
        values.ShouldContain("cpu: \"100m\"");
        values.ShouldContain("memory: \"512Mi\"");
    }

    [Fact]
    public async Task Deployment_ReadsTheOverridableFieldsFromValues()
    {
        using var dir = await GenerateAsync();

        var deployment = dir.Read("helm", "api", "templates", "deployment.yaml");
        deployment.ShouldContain("replicas: {{ .Values.replicaCount }}");
        deployment.ShouldContain("image: \"{{ if .Values.image.tag }}");
        deployment.ShouldContain("{{- toYaml .Values.resources | nindent 12 }}");
        // Nothing hard-coded is left behind next to the templated fields.
        deployment.ShouldNotContain("registry.example.com/myapp/api");
        deployment.ShouldNotContain("cpu: 100m");
        // The rest is the Kubernetes target's manifest, in the release's namespace.
        deployment.ShouldContain("namespace: {{ .Release.Namespace }}");
        deployment.ShouldContain("app.kubernetes.io/managed-by: deployify");
    }

    [Fact]
    public async Task EveryObject_GoesInTheReleasesNamespace_NotAHardCodedOne()
    {
        // So `helm install -n anything` puts every object where the release is; Deployify installs
        // into the service's own namespace, so what it deploys is the same.
        // Every chart of an app with a secret and an ingress (a domain gives the external service one).
        var manifest = Fixtures.ManifestWithSecret();
        foreach (var (name, resource) in Fixtures.Manifest().Resources)
        {
            manifest.Resources.TryAdd(name, resource);
        }

        using var dir = await GenerateAsync(Fixtures.Config(domain: "example.com"), manifest);

        var templates = Directory.GetFiles(dir.File("helm"), "*.yaml", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(Path.GetDirectoryName(f)) == "templates").ToArray();
        templates.Select(Path.GetFileName).ShouldContain("ingress.yaml");
        templates.Select(Path.GetFileName).ShouldContain("secret.yaml");
        foreach (var file in templates)
        {
            var namespaces = File.ReadAllLines(file).Where(l => l.TrimStart().StartsWith("namespace:", System.StringComparison.Ordinal)).ToList();
            namespaces.ShouldNotBeEmpty(Path.GetFileName(file));
            namespaces.ShouldAllBe(l => l.Trim() == "namespace: {{ .Release.Namespace }}", Path.GetFileName(file));
        }
    }

    [Fact]
    public async Task AServiceNameTooLongForAHelmRelease_StopsGeneration_BeforeAnythingIsWritten()
    {
        // 54 characters: a valid Kubernetes name, and test-{name} fits a namespace's 63, but not a release's 53.
        var tooLong = "a" + new string('b', 52) + "c";
        var alsoTooLong = "d" + new string('e', 54) + "f";
        var manifest = Fixtures.Manifest();
        manifest.Resources[tooLong] = manifest.Resources["worker"];
        manifest.Resources[alsoTooLong] = manifest.Resources["worker"];
        using var dir = new TempDir();

        var error = await Should.ThrowAsync<System.InvalidOperationException>(() => Target().GenerateAsync(
            manifest, Fixtures.Config(), dir.Path, TestContext.Current.CancellationToken));

        // Every name is listed at once, with its length and the limit.
        error.Message.ShouldContain($"'{tooLong}' is 54 characters");
        error.Message.ShouldContain($"'{alsoTooLong}' is 56 characters");
        error.Message.ShouldContain("Helm allows 53");
        Directory.Exists(dir.File("helm")).ShouldBeFalse();
    }

    [Fact]
    public async Task AServiceNameOf53Characters_IsAValidRelease()
    {
        var longest = "a" + new string('b', 51) + "c";
        var manifest = Fixtures.Manifest();
        manifest.Resources[longest] = manifest.Resources["worker"];
        using var dir = await GenerateAsync(manifest: manifest);

        File.Exists(dir.File("helm", longest, "Chart.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task ANewConfigValue_ChangesTheDeploymentTemplate_SoHelmRollsThePods()
    {
        // The ConfigMap is in the chart too, but the pods read it through envFrom and never again.
        using var before = await GenerateAsync();
        var manifest = Fixtures.Manifest();
        manifest.Resources["api"].Env!["ASPNETCORE_ENVIRONMENT"] = "Staging";
        using var after = await GenerateAsync(manifest: manifest);

        var template = before.Read("helm", "api", "templates", "deployment.yaml");
        template.ShouldMatch($"{KubernetesServiceManifest.ConfigHashAnnotation}: \"[0-9a-f]{{16}}\"");
        after.Read("helm", "api", "templates", "deployment.yaml").ShouldNotBe(template);
    }

    [Fact]
    public async Task APinnedContainerImage_IsSplitIntoRepositoryAndTag()
    {
        using var dir = await GenerateAsync();

        var values = dir.Read("helm", "redis", "values.yaml");
        values.ShouldContain("repository: \"docker.io/library/redis\"");
        values.ShouldContain("tag: \"7\"");
    }

    [Theory]
    [InlineData("registry.example.com/myapp/api:v1", "registry.example.com/myapp/api", "v1")]
    [InlineData("localhost:5000/api:2.0", "localhost:5000/api", "2.0")]
    [InlineData("localhost:5000/api", "localhost:5000/api", "")]
    [InlineData("redis@sha256:abc123", "redis@sha256:abc123", "")]
    [InlineData("redis", "redis", "")]
    public void SplitImage_SplitsAtTheTagOnly(string image, string repository, string tag)
        => HelmChartWriter.SplitImage(image).ShouldBe((repository, tag));

    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("registry.example.com/myapp/api:v1", "v1")]
    [InlineData("registry.example.com/myapp/api@" + Digest, "sha256:0123456789ab")]
    [InlineData("registry.example.com/myapp/api:v1@" + Digest, "v1@sha256:0123456789ab")]
    [InlineData("localhost:5000/api:2.0@sha256:abc", "2.0@sha256:abc")]
    [InlineData("localhost:5000/api", "latest")]
    [InlineData("redis", "latest")]
    public void AppVersion_IsTheTag_AndTheDigestOfAPinnedImage(string image, string appVersion)
        => HelmChartWriter.AppVersion(image).ShouldBe(appVersion);

    [Fact]
    public async Task AnImagePinnedByDigest_GivesTheChartAnAppVersionPerImage_NotLatest()
    {
        // helm history shows the app version of each revision: with "latest" every digest looked the same.
        var manifest = Fixtures.Manifest();
        manifest.Resources["redis"].Image = "docker.io/library/redis:7@" + Digest;
        using var dir = await GenerateAsync(manifest: manifest);

        var chart = dir.Read("helm", "redis", "Chart.yaml");
        chart.ShouldContain("appVersion: \"7@sha256:0123456789ab\"");
        // The image itself is still pulled by its full digest.
        dir.Read("helm", "redis", "values.yaml").ShouldContain($"repository: \"docker.io/library/redis:7@{Digest}\"");
    }

    [Fact]
    public async Task Ingress_TakesHostAndClassFromValues()
    {
        using var dir = await GenerateAsync(Fixtures.Config(domain: "example.com"));

        var ingress = dir.Read("helm", "api", "templates", "ingress.yaml");
        ingress.ShouldContain("host: {{ .Values.ingress.host | quote }}");
        ingress.ShouldContain("ingressClassName: {{ .Values.ingress.className | quote }}");
        var values = dir.Read("helm", "api", "values.yaml");
        values.ShouldContain("host: \"api.example.com\"");
        values.ShouldContain("className: \"nginx\"");
    }

    [Fact]
    public async Task WithoutAnIngress_ValuesHaveNoIngressSection()
    {
        using var dir = await GenerateAsync();

        dir.Read("helm", "api", "values.yaml").ShouldNotContain("ingress:");
        File.Exists(dir.File("helm", "api", "templates", "ingress.yaml")).ShouldBeFalse();
    }

    [Fact]
    public void LiteralTemplateBraces_AreEscapedForHelm()
    {
        // The Vault agent annotation is itself a Go template; Helm must print it, not run it.
        var escaped = HelmChartWriter.EscapeTemplateActions("{{ with secret \"kv/app\" }}{{ .Data.data.pw }}{{ end }}");

        escaped.ShouldBe(
            "{{ \"{{\" }} with secret \"kv/app\" {{ \"}}\" }}{{ \"{{\" }} .Data.data.pw {{ \"}}\" }}{{ \"{{\" }} end {{ \"}}\" }}");
    }

    [Fact]
    public async Task InlineSecrets_AreInTheChartsSecret_AndNotInValues()
    {
        using var dir = await GenerateAsync(manifest: Fixtures.ManifestWithSecret());

        SecretYaml.Values(dir.Read("helm", "pg", "templates", "secret.yaml")).ShouldContain(Fixtures.Secret);
        dir.Read("helm", "pg", "values.yaml").ShouldNotContain(Fixtures.Secret);
        dir.Read("helm", "pg", "templates", "configmap.yaml").ShouldNotContain(Fixtures.Secret);
    }

    [Fact]
    public async Task WithAnExternalBackend_NoSecretValueIsWritten()
    {
        var config = Fixtures.Config();
        config.Secrets.Backend = SecretBackendType.KubernetesSecret;
        using var dir = await GenerateAsync(config, Fixtures.ManifestWithSecret());

        File.Exists(dir.File("helm", "pg", "templates", "secret.yaml")).ShouldBeFalse();
        foreach (var file in Directory.GetFiles(dir.File("helm", "pg"), "*", SearchOption.AllDirectories))
        {
            File.ReadAllText(file).ShouldNotContain(Fixtures.Secret);
        }
    }

    [Fact]
    public async Task Regenerating_DropsTemplatesTheServiceNoLongerHas()
    {
        using var dir = await GenerateAsync(Fixtures.Config(domain: "example.com"));
        File.Exists(dir.File("helm", "api", "templates", "ingress.yaml")).ShouldBeTrue();

        await Target().GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), dir.Path, TestContext.Current.CancellationToken);

        File.Exists(dir.File("helm", "api", "templates", "ingress.yaml")).ShouldBeFalse();
    }

    [Fact]
    public async Task Templates_UseLfLineEndings()
    {
        using var dir = await GenerateAsync();

        Directory.GetFiles(dir.File("helm", "api"), "*.yaml", SearchOption.AllDirectories)
            .ShouldAllBe(f => !File.ReadAllText(f).Contains('\r'));
    }

    [Fact]
    public void TheChartsFolder_IsSeparateFromThePlainManifests()
        => HelmChartWriter.ChartDirectory("out", "api").ShouldBe(Path.Combine("out", "helm", "api"));

    [Fact]
    public async Task ExistingKubernetesTarget_StillWritesItsOwnManifests()
    {
        // The Helm chart and kubectl apply share the renderers; the namespace stays a kubectl file.
        var svc = (await new KubernetesManifestGenerator()
            .GenerateAsync(Fixtures.Manifest(), Fixtures.Config(), new KubernetesTargetConfig { NamespacePrefix = "test" }, TestContext.Current.CancellationToken))
            .Single(s => s.ServiceName == "api");

        KubernetesManifestGenerator.Render(svc).Select(f => f.FileName).ShouldBe(["namespace.yaml", "configmap.yaml", "deployment.yaml", "service.yaml"]);
    }

    [Fact]
    public async Task AnAutoscaledServicesChart_HasTheLeastAndMostPodsInItsValues()
    {
        using var dir = await GenerateAsync(Fixtures.Config().WithAutoscaling("api"));

        var values = dir.Read("helm", "api", "values.yaml");
        values.ShouldContain("autoscaling:\n  minReplicas: 2\n  maxReplicas: 10\n");
        values.ShouldNotContain("replicaCount");
        dir.Read("helm", "api", "templates", "deployment.yaml").ShouldNotContain("replicas:");
        var hpa = dir.Read("helm", "api", "templates", "hpa.yaml");
        hpa.ShouldContain("namespace: {{ .Release.Namespace }}");
        hpa.ShouldContain("minReplicas: {{ .Values.autoscaling.minReplicas }}");
        hpa.ShouldContain("maxReplicas: {{ .Values.autoscaling.maxReplicas }}");
        hpa.ShouldContain("averageUtilization: 80");
        dir.Read("helm", "worker", "values.yaml").ShouldContain("replicaCount: 2");
    }
}
