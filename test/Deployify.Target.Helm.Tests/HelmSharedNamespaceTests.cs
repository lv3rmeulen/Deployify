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
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Helm.Tests;

/// <summary>
/// kubernetes.namespace with Helm: every release in one namespace that already exists. Helm sets
/// <c>app.kubernetes.io/managed-by: Helm</c> on what it installs, as on every other team's release there,
/// so the environment's objects are told apart by <c>deployify/environment</c>.
/// </summary>
public sealed class HelmSharedNamespaceTests
{
    private const string Ns = "team";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HelmDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLoggerFactory.Instance, fake);

    private static EnvironmentConfig Config()
    {
        var config = Fixtures.Config();
        config.Name = "staging";
        config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(new { namespacePrefix = "test", @namespace = Ns });
        return config;
    }

    private static Dictionary<string, string> Staging(string app) => new()
    {
        ["app"] = app, ["app.kubernetes.io/managed-by"] = "Helm", [KubernetesSharedNamespace.EnvironmentLabel] = "staging"
    };

    /// <summary>
    /// The namespace, claimed by <paramref name="owner"/> (or no one), with these objects and Helm releases
    /// in it. kubectl lists only the objects its label selector matches, as the API server does.
    /// </summary>
    private sealed class Cluster
    {
        public string? Owner { get; set; }

        public List<(string Kind, string Name, Dictionary<string, string> Labels)> Objects { get; } = [];

        public List<string> Releases { get; } = [];

        public FakeProcessRunner Fake { get; }

        public Cluster(string? owner = null)
        {
            Owner = owner;
            Fake = new FakeProcessRunner()
                .When(c => c.FileName == "helm" && c.Args.Contains("status"), c =>
                {
                    var name = c.Args[c.Args.ToList().IndexOf("status") + 1];
                    return Releases.Contains(name)
                        ? new ProcessResult(0, $$$"""{"name":"{{{name}}}","namespace":"{{{Ns}}}","version":3,"info":{"status":"deployed"}}""", "")
                        : new ProcessResult(1, "", "Error: release: not found");
                })
                .When(c => c.FileName == "helm" && c.Args.Contains("list"), _ => new ProcessResult(0,
                    "[" + string.Join(",", Releases.Select(r => $$"""{"name":"{{r}}","namespace":"{{Ns}}","revision":"3","status":"deployed"}""")) + "]", ""))
                .When(c => c.FileName == "kubectl" && c.Args.Contains("configmap") && c.Args.Contains(KubernetesSharedNamespace.MarkerName) &&
                           c.Args.Contains("get"),
                    _ => new ProcessResult(0, Owner is null ? "" : $$$"""{"data":{"environment":"{{{Owner}}}"}}""", ""))
                .When(c => c.FileName == "kubectl" && c.Args.Contains("get") && c.Args.Any(a => a.Contains("persistentvolumeclaims")) &&
                           c.Args.Contains("-l"),
                    c => new ProcessResult(0, List(c.Args[c.Args.ToList().IndexOf("-l") + 1]), ""))
                .When(c => c.FileName == "kubectl" && c.Args.Contains("--server-side") && c.Stdin?.Contains(KubernetesSharedNamespace.MarkerName) == true,
                    c =>
                    {
                        Owner = JsonNode.Parse(c.Stdin!)!["data"]!["environment"]!.GetValue<string>();
                        return new ProcessResult(0, "1", "");
                    });
        }

        private string List(string selector) => new JsonObject
        {
            ["items"] = new JsonArray([.. Objects
                .Where(o => selector.Split(',').All(t => t.Split('=') is [var k, var v] && o.Labels.GetValueOrDefault(k) == v))
                .Select(o => (JsonNode)new JsonObject
                {
                    ["kind"] = o.Kind,
                    ["metadata"] = new JsonObject
                    {
                        ["name"] = o.Name, ["namespace"] = Ns,
                        ["labels"] = new JsonObject([.. o.Labels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)l.Value))])
                    }
                })])
        }.ToJsonString();

        /// <summary>Calls that would need rights outside the namespace, or change a Namespace.</summary>
        public IEnumerable<ProcessSpec> NamespaceCalls => Fake.Calls.Where(c =>
            c.Args.Any(a => a.Split(',').Contains("namespaces") || a == "namespace" || a == "--all-namespaces") ||
            c.Stdin?.Contains("\"kind\":\"Namespace\"") == true || c.Stdin?.Contains("kind: Namespace") == true);
    }

    [Fact]
    public async Task TheCharts_HaveNoNamespace_AndCarryTheEnvironmentsLabel()
    {
        using var dir = new TempDir();

        await Target(new FakeProcessRunner()).GenerateAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var templates = Path.Combine(dir.File("helm", "api"), "templates");
        File.Exists(Path.Combine(templates, "namespace.yaml")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(templates, "deployment.yaml")).ShouldContain($"{KubernetesSharedNamespace.EnvironmentLabel}: staging");
    }

    [Fact]
    public async Task Apply_ClaimsTheNamespace_AndInstallsEveryReleaseThere_WithoutTouchingANamespace()
    {
        using var dir = new TempDir();
        var cluster = new Cluster();
        var target = Target(cluster.Fake);
        await target.GenerateAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        cluster.Owner.ShouldBe("staging");
        var upgrade = cluster.Fake.Calls.First(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("api")).Args.ToList();
        upgrade[upgrade.IndexOf("--namespace") + 1].ShouldBe(Ns);
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_InAnotherEnvironmentsNamespace_IsRefused_BeforeAnyRelease()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("production");
        var target = Target(cluster.Fake);
        await target.GenerateAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        results.ShouldAllBe(r => !r.Success && r.Error!.Contains("belongs to environment 'production'"));
        cluster.Fake.Calls.ShouldNotContain(c => c.FileName == "helm" && c.Args.Contains("upgrade"));
    }

    [Fact]
    public async Task Apply_OverAnotherTeamsReleaseOfTheSameName_IsRefused_RatherThanUpgradeItWithThisChart()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("staging");
        cluster.Releases.Add("api");
        cluster.Objects.Add(("Deployment", "api-web", new() { ["app"] = "api-web", ["app.kubernetes.io/managed-by"] = "Helm" }));
        var target = Target(cluster.Fake);
        await target.GenerateAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var api = results.Single(r => r.ServiceName == "api");
        api.Success.ShouldBeFalse();
        api.Error!.ShouldContain("already has a Helm release named api that isn't environment 'staging''s");
        api.Error!.ShouldContain("helm uninstall api --namespace team");
        cluster.Fake.Calls.ShouldNotContain(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("api"));
        results.Single(r => r.ServiceName == "worker").Success.ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_UpgradesItsOwnRelease()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("staging");
        cluster.Releases.Add("api");
        cluster.Objects.Add(("Deployment", "api", Staging("api")));
        var target = Target(cluster.Fake);
        await target.GenerateAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        cluster.Fake.Calls.ShouldContain(c => c.FileName == "helm" && c.Args.Contains("upgrade") && c.Args.Contains("api"));
    }

    [Fact]
    public async Task Plan_ComparesItsOwnReleases_AndSeesOneThatLeft_ButNotAnotherTeams()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("staging");
        cluster.Releases.AddRange(["api", "old", "billing"]);
        cluster.Objects.Add(("Deployment", "api", Staging("api")));
        cluster.Objects.Add(("Deployment", "old", Staging("old")));
        cluster.Objects.Add(("Deployment", "billing", new() { ["app"] = "billing", ["app.kubernetes.io/managed-by"] = "Helm" }));
        cluster.Fake.When(["diff", "upgrade", "api"], new ProcessResult(0, "", ""));

        var diff = await Target(cluster.Fake).DiffAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        diff.Single(d => d.ServiceName == "api").Kind.ShouldBe(DiffKind.Unchanged);
        diff.Single(d => d.ServiceName == "worker").Kind.ShouldBe(DiffKind.Added);
        diff.Single(d => d.ServiceName == "old").Kind.ShouldBe(DiffKind.Removed);
        diff.ShouldNotContain(d => d.ServiceName == "billing");
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Plan_InAnotherEnvironmentsNamespace_SeesNoneOfItsReleases()
    {
        using var dir = new TempDir();
        var cluster = new Cluster("production");
        cluster.Releases.Add("api");
        cluster.Objects.Add(("Deployment", "api", Staging("api")));

        var diff = await Target(cluster.Fake).DiffAsync(Fixtures.Manifest(), Config(), dir.Path, Ct);

        diff.ShouldAllBe(d => d.Kind == DiffKind.Added);
    }

    [Fact]
    public async Task DeleteService_UninstallsItsOwnRelease_ThenWhatDeployifyWroteBesideIt()
    {
        var cluster = new Cluster("staging");
        cluster.Releases.Add("api");
        cluster.Objects.Add(("Deployment", "api", Staging("api")));

        await Target(cluster.Fake).DeleteServiceAsync(Config(), "api", new DeleteOptions(), Ct);

        var uninstall = cluster.Fake.Calls.FindIndex(c => c.FileName == "helm" && c.Args.Contains("uninstall") && c.Args.Contains("api"));
        uninstall.ShouldBeGreaterThanOrEqualTo(0);
        cluster.Fake.Calls[uninstall].Args.ShouldContain(Ns);
        cluster.Fake.Calls.FindIndex(c => c.FileName == "kubectl" && c.Args.Contains("delete") &&
                                          c.Args.Contains("app.kubernetes.io/managed-by=deployify,app=api"))
            .ShouldBeGreaterThan(uninstall);
        cluster.NamespaceCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteService_NeverUninstallsAnotherTeamsRelease()
    {
        var cluster = new Cluster("staging");
        cluster.Releases.Add("api");
        cluster.Objects.Add(("Deployment", "api", new() { ["app"] = "api", ["app.kubernetes.io/managed-by"] = "Helm" }));

        await Target(cluster.Fake).DeleteServiceAsync(Config(), "api", new DeleteOptions(), Ct);

        cluster.Fake.Calls.ShouldNotContain(c => c.FileName == "helm" && c.Args.Contains("uninstall"));
    }

    [Fact]
    public async Task ListManaged_IsTheEnvironmentsReleases()
    {
        var cluster = new Cluster("staging");
        cluster.Objects.Add(("Deployment", "api", Staging("api")));
        cluster.Objects.Add(("Deployment", "billing", new() { ["app"] = "billing", ["app.kubernetes.io/managed-by"] = "Helm" }));

        var managed = await Target(cluster.Fake).ListManagedAsync(Config(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }
}
