using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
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

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// kubernetes.namespace: every service in one namespace that already exists, claimed for one
/// environment, with no Namespace ever created, labelled, listed or deleted.
/// </summary>
public sealed class KubernetesSharedNamespaceTests
{
    private const string Ns = "team";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentConfig Config(string environment = "staging", object? extra = null)
    {
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Kubernetes), "kubernetes",
            extra ?? new { namespacePrefix = "test", @namespace = Ns, defaultReplicas = 1 });
        config.Name = environment;
        return config;
    }

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

    /// <summary>
    /// A namespace with a claim (or none) and objects in it, which kubectl answers about as the API server
    /// would: a list only holds the objects its label selector matches.
    /// </summary>
    private sealed class Cluster
    {
        public string? Owner { get; set; }

        /// <summary>The environment "staging"'s objects, as the Kubernetes target writes them.</summary>
        public List<(string Kind, string App)> Objects { get; } = [];

        /// <summary>Objects with labels of their own: a Helm release's, another team's.</summary>
        public List<(string Kind, string Name, Dictionary<string, string> Labels)> Others { get; } = [];

        public FakeProcessRunner Kubectl { get; }

        public Cluster(string? owner = null)
        {
            Owner = owner;
            Kubectl = new FakeProcessRunner()
                .When(s => s.Args.Contains("get") && s.Args.Contains("configmap") && s.Args.Contains(KubernetesSharedNamespace.MarkerName),
                    _ => new ProcessResult(0, Marker(), ""))
                .When(s => s.Args.Contains(KubernetesSharedNamespace.ServiceKinds), s => new ProcessResult(0, List(Selector(s)), ""))
                .When(s => s.Args.Count > 2 && s.Args[0] == "get" && s.Args[1] is "deployment" or "service",
                    s => new ProcessResult(0, Named(s.Args[1], s.Args[2]), ""))
                .When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains(KubernetesSharedNamespace.MarkerName) == true, s =>
                {
                    Owner = JsonNode.Parse(s.Stdin!)!["data"]![KubernetesSharedNamespace.MarkerKey]!.GetValue<string>();
                    return new ProcessResult(0, "1", "");
                });
        }

        public static Dictionary<string, string> StagingLabels(string app, string managedBy = "deployify") => new()
        {
            ["app"] = app, ["app.kubernetes.io/managed-by"] = managedBy, [KubernetesSharedNamespace.EnvironmentLabel] = "staging"
        };

        private IEnumerable<(string Kind, string Name, Dictionary<string, string> Labels)> All
            => Objects.Select(o => (o.Kind, o.App, StagingLabels(o.App))).Concat(Others);

        private static string? Selector(ProcessSpec s)
        {
            var i = s.Args.ToList().IndexOf("-l");
            return i >= 0 && i + 1 < s.Args.Count ? s.Args[i + 1] : null;
        }

        private static bool Matches(Dictionary<string, string> labels, string? selector)
            => selector is null || selector.Split(',').All(term => term.Split('=') is [var key, var value] && labels.GetValueOrDefault(key) == value);

        private string Marker() => Owner is null
            ? ""
            : new JsonObject { ["data"] = new JsonObject { [KubernetesSharedNamespace.MarkerKey] = Owner } }.ToJsonString();

        private string List(string? selector) => new JsonObject
        {
            ["items"] = new JsonArray([.. All.Where(o => Matches(o.Labels, selector)).Select(Json)])
        }.ToJsonString();

        private string Named(string kind, string name)
            => All.FirstOrDefault(o => o.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) && o.Name == name) is { Kind: not null } o
                ? Json(o).ToJsonString()
                : "";

        private static JsonNode Json((string Kind, string Name, Dictionary<string, string> Labels) o) => new JsonObject
        {
            ["kind"] = o.Kind,
            ["metadata"] = new JsonObject
            {
                ["name"] = o.Name, ["namespace"] = Ns,
                ["labels"] = new JsonObject([.. o.Labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))])
            }
        };

        /// <summary>Calls that would need rights outside the namespace, or change a Namespace.</summary>
        public IEnumerable<ProcessSpec> NamespaceCalls => Kubectl.Calls.Where(c =>
            c.Args.Any(a => a.Split(',').Contains("namespaces") || a == "namespace" || a == "--all-namespaces") ||
            c.Stdin?.Contains("\"kind\":\"Namespace\"") == true || c.Stdin?.Contains("kind: Namespace") == true);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task EveryServiceGoesIntoTheNamespace_WithNoNamespaceObject()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        foreach (var service in new[] { "api", "worker", "redis" })
        {
            File.Exists(Path.Combine(dir.Path, service, "namespace.yaml")).ShouldBeFalse();
            File.ReadAllText(Path.Combine(dir.Path, service, "deployment.yaml")).ShouldContain($"namespace: {Ns}\n");
        }

        KubernetesDeploymentTarget.SecretsNamespace(KubernetesDeploymentTarget.GetConfig(Config())).ShouldBe(Ns);
    }

    [Fact]
    public async Task ANamespaceYamlLeftFromBefore_IsDeleted_SoApplyWontCreateTheOldNamespace()
    {
        using var dir = new TempDir();
        var perService = Config(extra: new { namespacePrefix = "test" });
        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.SimpleManifest(), perService, dir.Path, Ct);
        File.Exists(Path.Combine(dir.Path, "api", "namespace.yaml")).ShouldBeTrue();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        File.Exists(Path.Combine(dir.Path, "api", "namespace.yaml")).ShouldBeFalse();
    }

    [Fact]
    public async Task EveryObject_CarriesTheEnvironmentsLabel_OnlyInASharedNamespace()
    {
        using var shared = new TempDir();
        using var own = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.SimpleManifest(), Config(), shared.Path, Ct);
        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.SimpleManifest(), Config(extra: new { namespacePrefix = "test" }),
            own.Path, Ct);

        foreach (var file in new[] { "deployment.yaml", "service.yaml", "configmap.yaml" })
        {
            File.ReadAllText(Path.Combine(shared.Path, "api", file)).ShouldContain($"{KubernetesSharedNamespace.EnvironmentLabel}: staging");
            File.ReadAllText(Path.Combine(own.Path, "api", file)).ShouldNotContain(KubernetesSharedNamespace.EnvironmentLabel);
        }
    }

    [Theory]
    [InlineData("staging", "staging")]
    [InlineData("pr-42", "pr-42")]
    [InlineData("Prod_EU.1", "Prod_EU.1")]
    public void AnEnvironmentName_ThatIsALabelValue_IsUsedAsItIs(string environment, string value)
        => KubernetesSharedNamespace.LabelValue(environment).ShouldBe(value);

    [Fact]
    public void AnEnvironmentName_ThatIsntALabelValue_GetsAHash_SoTwoNamesNeverShareOne()
    {
        var slash = KubernetesSharedNamespace.LabelValue("feature/login");
        var dash = KubernetesSharedNamespace.LabelValue("feature-login");
        var longName = KubernetesSharedNamespace.LabelValue(new string('a', 80));

        slash.ShouldStartWith("feature-login-");
        slash.ShouldNotBe(dash);
        longName.Length.ShouldBeLessThanOrEqualTo(63);
        KubernetesSharedNamespace.LabelValue("--").Length.ShouldBe(8);
    }

    // ── What's whose ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AServiceIsFoundByTheEnvironmentsLabel_SoAHelmReleaseOfItCounts_AndAnotherTeamsDoesnt()
    {
        var cluster = new Cluster("staging");
        cluster.Others.Add(("Deployment", "api", Cluster.StagingLabels("api", managedBy: "Helm")));
        cluster.Others.Add(("Deployment", "billing", new() { ["app"] = "billing", ["app.kubernetes.io/managed-by"] = "Helm" }));
        cluster.Others.Add(("Deployment", "old", new() { ["app"] = "old", ["app.kubernetes.io/managed-by"] = "deployify" }));

        var managed = await Target(cluster.Kubectl).ListManagedAsync(Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }

    [Fact]
    public void Services_AreFoundByTheirAppLabel_AndOnesWithOnlyVolumesLeftAreDataOnly()
    {
        var json = new JsonObject
        {
            ["items"] = new JsonArray(
                Item("Deployment", "api"), Item("ConfigMap", "api"), Item("PersistentVolumeClaim", "api"),
                Item("Job", "migrate"),
                Item("PersistentVolumeClaim", "db"),
                Item("ConfigMap", null, role: "environment"),
                Item("ConfigMap", null))
        }.ToJsonString();

        var (services, dataOnly) = KubernetesSharedNamespace.Services(json);

        services.ShouldBe(["api", "migrate"]);
        dataOnly.ShouldBe(["db"]);

        static JsonNode Item(string kind, string? app, string? role = null)
        {
            var labels = new JsonObject { ["app.kubernetes.io/managed-by"] = "deployify" };
            if (app is not null)
            {
                labels["app"] = app;
            }

            if (role is not null)
            {
                labels["deployify/role"] = role;
            }

            return new JsonObject { ["kind"] = kind, ["metadata"] = new JsonObject { ["labels"] = labels } };
        }
    }

    [Fact]
    public void ACanaryOrPreviewWithPodsOfItsOwn_IsItsServices_NotAServiceOfItsOwn()
    {
        var json = new JsonObject
        {
            ["items"] = new JsonArray(
                new JsonObject { ["kind"] = "Deployment", ["metadata"] = new JsonObject { ["labels"] = new JsonObject { ["app"] = "api" } } },
                new JsonObject
                {
                    ["kind"] = "Service",
                    ["metadata"] = new JsonObject
                    {
                        ["labels"] = new JsonObject { ["app"] = "api-canary", [Manifests.CandidateManifests.CandidateOfLabel] = "api" }
                    }
                })
        }.ToJsonString();

        KubernetesSharedNamespace.Services(json).Services.ShouldBe(["api"]);
    }

    [Fact]
    public async Task Plan_InANamespaceNotClaimedYet_ShowsEveryServiceAsNew_WithoutListingNamespaces()
    {
        using var dir = new TempDir();
        var cluster = new Cluster();

        var plan = await Target(cluster.Kubectl).PlanAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        plan.ToCreate.ShouldBe(["api", "worker", "redis"], ignoreOrder: true);
        plan.Unknown.ShouldBeEmpty();
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Plan_InItsOwnNamespace_ComparesWhatsThere_AndSeesAServiceThatLeft()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("staging");
        cluster.Objects.AddRange([("Deployment", "api"), ("Deployment", "old")]);

        var diff = await Target(cluster.Kubectl).DiffAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        diff.Single(d => d.ServiceName == "api").Kind.ShouldNotBe(DiffKind.Added);
        diff.Single(d => d.ServiceName == "worker").Kind.ShouldBe(DiffKind.Added);
        diff.Single(d => d.ServiceName == "old").Kind.ShouldBe(DiffKind.Removed);
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Plan_InAnotherEnvironmentsNamespace_SeesNoneOfItsServices()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("production");
        cluster.Objects.Add(("Deployment", "api"));

        var diff = await Target(cluster.Kubectl).DiffAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        diff.ShouldAllBe(d => d.Kind == DiffKind.Added);
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_ClaimsTheNamespace_AndNeverCreatesOrLabelsOne()
    {
        using var dir = new TempDir();
        var cluster = new Cluster();
        var target = Target(cluster.Kubectl);
        await target.PlanAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        cluster.Owner.ShouldBe("staging");
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_InAnotherEnvironmentsNamespace_IsRefused_BeforeAnythingIsApplied()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("production");
        var target = Target(cluster.Kubectl);
        await target.PlanAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("belongs to environment 'production'"));
        results[0].Error!.ShouldContain($"kubectl delete configmap {KubernetesSharedNamespace.MarkerName} -n {Ns}");
        cluster.Owner.ShouldBe("production");
        cluster.Kubectl.Calls.ShouldNotContain(c => c.Args.Contains("apply") && !c.Args.Contains("--server-side"));
    }

    [Fact]
    public async Task Apply_ToANamespaceThatDoesntExist_SaysToCreateIt()
    {
        using var dir = new TempDir();
        var cluster = new Cluster();
        cluster.Kubectl.When(s => s.Args.Contains("--server-side") && s.Stdin?.Contains(KubernetesSharedNamespace.MarkerName) == true,
            _ => new ProcessResult(1, "", "Error from server (NotFound): namespaces \"team\" not found"));
        var target = Target(cluster.Kubectl);
        await target.PlanAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        var api = (await target.ApplyAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct)).Single(r => r.ServiceName == "api");

        api.Success.ShouldBeFalse();
        api.Error!.ShouldContain("Couldn't claim namespace team");
        api.Error!.ShouldContain("oc new-project team");
    }

    [Fact]
    public async Task Apply_OverAnotherTeamsDeploymentOfTheSameName_IsRefused_AndOverItsOwnGoesAhead()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("staging");
        cluster.Objects.Add(("Deployment", "worker"));
        cluster.Others.Add(("Deployment", "api", new() { ["app"] = "api" }));
        var target = Target(cluster.Kubectl);
        await target.PlanAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.SimpleManifest(), Config(), dir.Path, Ct);

        var api = results.Single(r => r.ServiceName == "api");
        api.Success.ShouldBeFalse();
        api.Error!.ShouldContain("already has a deployment named api that isn't environment 'staging''s");
        results.Single(r => r.ServiceName == "worker").Success.ShouldBeTrue();
        cluster.Kubectl.Calls.ShouldNotContain(c => c.Stdin != null && c.Stdin.Contains("name: api\n") && c.Stdin.Contains("kind: Deployment"));
    }

    // ── Prune, delete, destroy ────────────────────────────────────────────────

    [Fact]
    public async Task DeleteService_FindsItsObjectsByTheEnvironmentsLabel_WhicheverToolWroteThem()
    {
        var cluster = new Cluster("staging");
        cluster.Others.Add(("Deployment", "api", Cluster.StagingLabels("api", managedBy: "Helm")));

        await Target(cluster.Kubectl).DeleteServiceAsync(Config(), "api", new DeleteOptions { RemoveVolumes = true }, Ct);

        var deletes = cluster.Kubectl.Calls.Where(c => c.Args.Contains("delete")).ToList();
        deletes.ShouldContain(c => c.Args.Any(a => a.StartsWith("deployments,services,jobs,configmaps,secrets,serviceaccounts,ingresses")) &&
                                   c.Args.Contains($"{KubernetesSharedNamespace.EnvironmentLabel}=staging,app=api"));
        // What Deployify writes beside the objects, such as the service's Secret, has only Deployify's label.
        deletes.ShouldContain(c => c.Args.Contains("configmaps,secrets") && c.Args.Contains("app.kubernetes.io/managed-by=deployify,app=api"));
    }

    [Fact]
    public void Prune_OnlyEverTakesTheServicesOwnObjects()
    {
        var svc = new KubernetesServiceManifest { ServiceName = "api", Namespace = Ns, SharedNamespace = true };
        var live = new JsonObject
        {
            ["items"] = new JsonArray(
                Obj("Ingress", "api", "api"),           // api's, no longer generated: stale
                Obj("Ingress", "worker", "worker"),     // another service's
                Obj("ConfigMap", "deployify-environment", null))
        }.ToJsonString();

        KubernetesPruner.Stale(live, new HashSet<(string, string)>(), svc).ShouldBe([new StaleObject("Ingress", "api")]);

        static JsonNode Obj(string kind, string name, string? app) => new JsonObject
        {
            ["kind"] = kind,
            ["metadata"] = new JsonObject
            {
                ["name"] = name,
                ["labels"] = app is null
                    ? new JsonObject { ["app.kubernetes.io/managed-by"] = "deployify" }
                    : new JsonObject { ["app.kubernetes.io/managed-by"] = "deployify", ["app"] = app }
            }
        };
    }

    [Fact]
    public async Task ListManaged_IsTheEnvironmentsServicesInTheNamespace()
    {
        var cluster = new Cluster("staging");
        cluster.Objects.AddRange([("Deployment", "api"), ("Service", "api"), ("Job", "migrate"), ("PersistentVolumeClaim", "db")]);

        var managed = await Target(cluster.Kubectl).ListManagedAsync(Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api", "migrate"]);
        managed.First().TargetId.ShouldBe($"{Ns}/api");
        (await Target(new Cluster("production") { Objects = { ("Deployment", "api") } }.Kubectl).ListManagedAsync(Config(), Ct))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteService_DeletesItsOwnObjects_NotTheNamespace()
    {
        var cluster = new Cluster("staging");
        cluster.Objects.Add(("Deployment", "api"));

        await Target(cluster.Kubectl).DeleteServiceAsync(Config(), "api", new DeleteOptions(), Ct);

        var deletes = cluster.Kubectl.Calls.Where(c => c.Args.Contains("delete")).ToList();
        deletes.ShouldNotBeEmpty();
        deletes.ShouldAllBe(c => c.Args.Contains("-n") && c.Args.Contains(Ns));
        deletes.ShouldContain(c => c.Args.Contains("app.kubernetes.io/managed-by=deployify,app=api"));
        deletes.ShouldContain(c => c.Args.Contains("app.kubernetes.io/managed-by=deployify,deployify/rollback-of=api"));
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteService_OfAnotherEnvironment_DeletesNothing()
    {
        var cluster = new Cluster("production");
        cluster.Objects.Add(("Deployment", "api"));

        await Target(cluster.Kubectl).DeleteServiceAsync(Config(), "api", new DeleteOptions(), Ct);

        cluster.Kubectl.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
    }

    [Fact]
    public async Task DeleteService_KeepsItsVolumes_UnlessAsked()
    {
        var cluster = new Cluster("staging");
        cluster.Objects.Add(("Deployment", "db"));
        cluster.Kubectl.When(["get", "persistentvolumeclaims"], new ProcessResult(0, "db-data", ""));

        await Target(cluster.Kubectl).DeleteServiceAsync(Config(), "db", new DeleteOptions(), Ct);
        cluster.Kubectl.Calls.ShouldNotContain(c => c.Args.Contains("delete") && c.Args.Contains("persistentvolumeclaims"));

        await Target(cluster.Kubectl).DeleteServiceAsync(Config(), "db", new DeleteOptions { RemoveVolumes = true }, Ct);
        cluster.Kubectl.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains("persistentvolumeclaims"));
    }

    [Fact]
    public async Task Destroy_GivesTheNamespaceUp_OnceNothingOfTheEnvironmentIsLeft()
    {
        var cluster = new Cluster("staging");

        var removed = await Target(cluster.Kubectl).DestroyEnvironmentAsync(Config(), new DeleteOptions(), Ct);

        removed.ShouldContain(r => r.Contains($"the claim on namespace {Ns}"));
        cluster.Kubectl.Calls.ShouldContain(c => c.Args.Contains("delete") && c.Args.Contains(KubernetesSharedNamespace.MarkerName));
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Destroy_KeepsTheClaim_WhileAServicesVolumesAreKept()
    {
        var cluster = new Cluster("staging");
        cluster.Objects.Add(("PersistentVolumeClaim", "db"));

        var removed = await Target(cluster.Kubectl).DestroyEnvironmentAsync(Config(), new DeleteOptions(), Ct);

        removed.ShouldBeEmpty();
        cluster.Kubectl.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
    }

    // ── Names ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ANamespaceNameKubernetesRejects_Fails()
        => Should.Throw<InvalidOperationException>(() => KubernetesNames.Check(
                new EnvironmentConfig(), new KubernetesTargetConfig { NamespacePrefix = "test", Namespace = "Team_1" }, ["api"]))
            .Message.ShouldContain("kubernetes.namespace 'Team_1' isn't a namespace name");

    [Fact]
    public void AServiceNamedLikeAnothersCanary_CantShareTheNamespace()
    {
        var config = new EnvironmentConfig { Rollout = new RolloutConfig { Strategy = RolloutStrategyKind.Canary } };
        var cfg = new KubernetesTargetConfig { NamespacePrefix = "test", Namespace = Ns };

        var ex = Should.Throw<InvalidOperationException>(() => KubernetesNames.Check(config, cfg, ["api", "api-canary"]));

        ex.Message.ShouldContain("'api-canary' and 'api' can't share namespace team");
        // A namespace each keeps them apart.
        KubernetesNames.Check(config, new KubernetesTargetConfig { NamespacePrefix = "test" }, ["api", "api-canary"]);
    }

    // ── Dashboard ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheDashboard_ListsOnlyInTheNamespace()
    {
        var kubectl = new FakeProcessRunner()
            .When(["get", "configmap", KubernetesSharedNamespace.MarkerName],
                new ProcessResult(0, """{ "data": { "environment": "staging" } }""", ""))
            .When(["get", "deployments,services,ingresses,configmaps"], new ProcessResult(0, """
                { "items": [ { "kind": "Deployment", "metadata": { "name": "api", "namespace": "team" },
                  "spec": { "replicas": 1 }, "status": { "readyReplicas": 1 } } ] }
                """, ""))
            .When(["get", "pods"], new ProcessResult(0, """{ "items": [] }""", ""));
        var target = Target(kubectl);

        await using var source = target.CreateResourceSource(Config(), new() { PollInterval = TimeSpan.FromMilliseconds(5) },
            NullLoggerFactory.Instance);
        IReadOnlyList<Deployify.Core.ResourceSources.ResourceSnapshot>? set = null;
        await foreach (var first in source.WatchAsync(Ct))
        {
            set = first;
            break;
        }

        set!.ShouldContain(r => r.Name == "api");
        source.DisplayName.ShouldContain("namespace team");
        kubectl.Calls.ShouldNotContain(c => c.Args.Contains("--all-namespaces"));
        kubectl.Calls.ShouldContain(c => c.Args.Contains("pods") && c.Args.Contains("-n") && c.Args.Contains(Ns));
    }
}
