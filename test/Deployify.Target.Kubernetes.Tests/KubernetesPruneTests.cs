using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.SecretBackends;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Kubernetes.Tests;

/// <summary>
/// What a service stops generating leaves the cluster: kubectl apply only creates and updates, so an
/// Ingress used to stay, and the service stay public, after its endpoint stopped being external.
/// </summary>
public sealed class KubernetesPruneTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

    /// <summary><c>kubectl get … -o json</c> listing objects as (kind, name, extra labels).</summary>
    private static string Live(params (string Kind, string Name, Dictionary<string, string>? Labels)[] objects)
        => JsonSerializer.Serialize(new
        {
            kind = "List",
            items = objects.Select(o => new
            {
                kind = o.Kind,
                metadata = new
                {
                    name = o.Name,
                    labels = new Dictionary<string, string>(o.Labels ?? []) { ["app.kubernetes.io/managed-by"] = "deployify" }
                }
            })
        });

    private static KubernetesServiceManifest Service(SecretBackendType backend = SecretBackendType.Inline) => new()
    {
        ServiceName = "api",
        Namespace = "test-api",
        SecretBackend = backend,
        // Only whether there is a secret matters here, not its value.
        SecretEnv = { ["PASSWORD"] = null! }
    };

    [Fact]
    public void WhatTheFilesNoLongerHold_IsStale_ButWhatDeployifyKeepsOnPurposeIsNot()
    {
        var live = Live(
            ("Deployment", "api", null),
            ("Ingress", "api", null),                                                     // endpoint no longer external
            ("ConfigMap", "api-config", null),
            ("ConfigMap", "api-config-rollback-g7", new() { ["deployify/rollback-of"] = "api" }),
            ("Deployment", "api-canary", new() { ["deployify/candidate-of"] = "api" }),
            ("Secret", "api-secrets", null),                                              // applied from memory
            ("Secret", "deployify-registry", new() { ["deployify/role"] = "registry" }),
            ("Secret", "deployify-parameters", null),
            ("Secret", "deployify-state-0a1b", new() { ["deployify.io/state"] = "true" }),
            ("ServiceAccount", "api", null));                                             // was there for Vault
        var expected = new HashSet<(string, string)> { ("Deployment", "api"), ("ConfigMap", "api-config") };
        var svc = Service(SecretBackendType.KubernetesSecret);
        svc.RegistrySecret = new RegistryPullSecret("deployify-registry", "registry.example.com", "u", "env:P");

        var stale = KubernetesPruner.Stale(live, expected, svc);

        stale.ShouldBe([new StaleObject("Ingress", "api"), new StaleObject("ServiceAccount", "api")]);
    }

    [Fact]
    public void TheSecretAppliedFromMemory_IsStale_OnceTheValuesLiveElsewhere()
    {
        // KubernetesSecret → Vault for a project, and registryCredentials taken out: the values are in
        // Vault now, but the old Secret still holds them, and nothing pulls with the registry login.
        var svc = Service(SecretBackendType.Vault);
        svc.IsProject = true;

        var stale = KubernetesPruner.Stale(Live(("Secret", "api-secrets", null), ("Secret", "deployify-registry", null)),
            new HashSet<(string, string)>(), svc);

        stale.ShouldBe([new StaleObject("Secret", "api-secrets"), new StaleObject("Secret", "deployify-registry")]);
    }

    [Fact]
    public async Task Apply_DeletesAnIngressTheServiceNoLongerHas()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(p => p.Args.Contains("get") && p.Args.Any(a => a.StartsWith("deployments,", System.StringComparison.Ordinal)),
                _ => new ProcessResult(0, Live(("Deployment", "api", null), ("Ingress", "api", null)), ""));
        var target = Target(fake);
        await target.PlanAsync(Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        results.Single().Success.ShouldBeTrue(results.Single().Error);
        fake.Single("delete", "ingress", "api", "-n", "test-api");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete") && c.Args.Contains("deployment"));
    }

    [Fact]
    public async Task Plan_ListsWhatApplyWouldDelete_EvenWhenTheFilesMatch()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0, KubernetesNamespaceList.Of("test", "test-api"), ""))
            .When(["diff"], new ProcessResult(0, "", ""))
            .When(p => p.Args.Contains("get") && p.Args.Any(a => a.StartsWith("deployments,", System.StringComparison.Ordinal)),
                _ => new ProcessResult(0, Live(("Deployment", "api", null), ("Ingress", "api", null)), ""));

        var diff = await Target(fake).DiffAsync(Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        var entry = diff.Single();
        entry.Kind.ShouldBe(DiffKind.Changed);
        entry.NewValue!.ShouldContain("Ingress api");
    }

    [Fact]
    public async Task Plan_IsUnchanged_WhenNothingIsStale()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0, KubernetesNamespaceList.Of("test", "test-api"), ""))
            .When(["diff"], new ProcessResult(0, "", ""))
            .When(p => p.Args.Contains("get") && p.Args.Any(a => a.StartsWith("deployments,", System.StringComparison.Ordinal)),
                _ => new ProcessResult(0, Live(("Deployment", "api", null), ("Service", "api", null)), ""));

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        plan.Unchanged.ShouldBe(["api"]);
    }

    [Fact]
    public async Task AFileTheServiceNoLongerHas_IsDeletedFromTheOutputFolder()
    {
        using var dir = new TempDir();
        var svcDir = Path.Combine(dir.Path, "api");
        Directory.CreateDirectory(svcDir);
        File.WriteAllText(Path.Combine(svcDir, "configmap.yaml"), "kind: ConfigMap\n");
        File.WriteAllText(Path.Combine(svcDir, "ingress.yaml"), "kind: Ingress\n");
        File.WriteAllText(Path.Combine(svcDir, "notes.txt"), "mine");
        var config = Fixtures.KubernetesConfig();
        var svc = (await new KubernetesManifestGenerator().GenerateAsync(
            Fixtures.SingleService("api"), config, KubernetesDeploymentTarget.GetConfig(config), Ct)).Single();
        svc.Env.Clear();

        await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);

        File.Exists(Path.Combine(svcDir, "configmap.yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(svcDir, "ingress.yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(svcDir, "deployment.yaml")).ShouldBeTrue();
        File.Exists(Path.Combine(svcDir, "notes.txt")).ShouldBeTrue();
    }
}
