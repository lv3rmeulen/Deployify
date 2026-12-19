using System;
using System.Collections.Generic;
using System.Linq;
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
/// Which namespaces an environment owns: those named exactly {prefix}-{their service label}, not
/// every labelled namespace whose name starts with the prefix. Two environments with prefixes
/// "test" and "test-staging" share a cluster in these tests.
/// </summary>
public sealed class KubernetesNamespaceOwnershipTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

    private static Dictionary<string, string> Labels(string? service, bool managed = true)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (managed)
        {
            labels["app.kubernetes.io/managed-by"] = "deployify";
        }

        if (service is not null)
        {
            labels["deployify/service"] = service;
        }

        return labels;
    }

    [Theory]
    [InlineData("test-api", "api", true, true)]
    [InlineData("test-staging-api", "api", true, false)]          // service "api" of prefix test-staging
    [InlineData("test-staging-api", "staging-api", true, true)]   // service "staging-api" of prefix test
    [InlineData("testing-api", "api", true, false)]
    [InlineData("test-api", null, true, false)]                    // labelled by hand, no service
    [InlineData("test-api", "api", false, false)]                  // not Deployify's
    [InlineData("Test-api", "api", true, false)]
    public void Owns_IsTheExactName(string name, string? service, bool managed, bool owned)
        => KubernetesNamespaces.Owns("test", name, Labels(service, managed)).ShouldBe(owned);

    [Fact]
    public void Conflict_NamesTheOtherEnvironment()
    {
        // "test" + "staging-api" and "test-staging" + "api" both make test-staging-api.
        var conflict = KubernetesNamespaces.Conflict("staging-api", "test-staging-api", Labels("api"));

        conflict.ShouldNotBeNull();
        conflict.ShouldContain("'api'");
        conflict.ShouldContain("'test-staging'");
        conflict.ShouldContain("--kubernetes-namespace-prefix");
    }

    [Fact]
    public void Conflict_IsNone_ForItsOwnNamespace_ANewOne_OrOneNotDeployifys()
    {
        KubernetesNamespaces.Conflict("api", "test-api", Labels("api")).ShouldBeNull();
        KubernetesNamespaces.Conflict("api", "test-api", null).ShouldBeNull();
        // A namespace made beforehand by hand (with quotas, say) is taken over, as before.
        KubernetesNamespaces.Conflict("api", "test-api", Labels(null, managed: false)).ShouldBeNull();
    }

    [Fact]
    public async Task ListManaged_LeavesOutAnotherEnvironmentsNamespaces()
    {
        var fake = new FakeProcessRunner().When(["get", "namespaces"], new ProcessResult(0,
            KubernetesNamespaceList.Json(("test-api", "api"), ("test-staging-api", "api"), ("test-staging-web", "web")), ""));

        var managed = await Target(fake).ListManagedAsync(Fixtures.KubernetesConfig(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }

    [Fact]
    public async Task Plan_DoesntListAnotherEnvironmentsServicesAsRemoved()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0,
                KubernetesNamespaceList.Json(("test-api", "api"), ("test-staging-api", "api")), ""))
            .When(["diff"], new ProcessResult(0, "", ""));

        var plan = await Target(fake).PlanAsync(Fixtures.SingleService("api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        plan.ToDelete.ShouldBeEmpty();
        plan.Unchanged.ShouldBe(["api"]);
    }

    [Fact]
    public async Task Prune_OfAServiceWhoseNameRunsIntoAnotherPrefix_LeavesTheOtherEnvironmentAlone()
    {
        // In "test", a service "staging-api" would be test-staging-api: that namespace is
        // "test-staging"'s service "api", so it isn't "test"'s to delete.
        var fake = new FakeProcessRunner().When(["get", "namespaces"], new ProcessResult(0,
            KubernetesNamespaceList.Json(("test-staging-api", "api")), ""));

        await Target(fake).DeleteServiceAsync(Fixtures.KubernetesConfig(), "staging-api", new DeleteOptions(), Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
    }

    [Theory]
    [InlineData("deployify.io/state=true", "Deployify's state")]
    [InlineData("app.kubernetes.io/managed-by=deployify", "generated parameter values")]
    public async Task Delete_RefusesANamespaceHoldingDeployifysOwnData(string selector, string what)
    {
        // A service named "system" next to the KubernetesSecret backend's test-system, from before
        // the generator refused it, or one named "state" next to the state backend's namespace.
        var fake = new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0, KubernetesNamespaceList.Json(("test-system", "system")), ""))
            .When(p => p.Args.Contains("secret") && p.Args.Contains(selector),
                _ => new ProcessResult(0, selector.StartsWith("deployify.io") ? "deployify-state-0a1b" : "deployify-parameters", ""));

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(fake).DeleteServiceAsync(Fixtures.KubernetesConfig(), "system", new DeleteOptions(), Ct));

        ex.Message.ShouldContain(what);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("delete"));
    }

    [Fact]
    public async Task Apply_RefusesANamespaceThatIsAnotherEnvironmentsService()
    {
        using var dir = new TempDir();
        var fake = new FakeProcessRunner()
            .When(["get", "namespace", "test-staging-api"], new ProcessResult(0,
                """{"kind":"Namespace","metadata":{"name":"test-staging-api","labels":{"app.kubernetes.io/managed-by":"deployify","deployify/service":"api"}}}""", ""));
        var target = Target(fake);
        await target.PlanAsync(Fixtures.SingleService("staging-api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        var results = await target.ApplyAsync(Fixtures.SingleService("staging-api"), Fixtures.KubernetesConfig(), dir.Path, Ct);

        results.Single().Success.ShouldBeFalse();
        results.Single().Error!.ShouldContain("'test-staging'");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("apply"));
    }

    [Fact]
    public async Task Generate_RefusesAServiceInTheSecretsNamespace()
    {
        var config = Fixtures.KubernetesConfig();
        config.Secrets.Backend = Core.SecretBackends.SecretBackendType.KubernetesSecret;

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => new KubernetesManifestGenerator().GenerateAsync(
                Fixtures.SingleService("system"), config, KubernetesDeploymentTarget.GetConfig(config), Ct));

        ex.Message.ShouldContain("test-system");
    }

    [Fact]
    public async Task Generate_AllowsAServiceNamedSystem_WithoutTheKubernetesSecretBackend()
    {
        var config = Fixtures.KubernetesConfig();

        var services = await new KubernetesManifestGenerator().GenerateAsync(
            Fixtures.SingleService("system"), config, KubernetesDeploymentTarget.GetConfig(config), Ct);

        services.Single().Namespace.ShouldBe("test-system");
    }
}
