using System;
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
/// A container's entrypoint, args and volumes from the AppHost reach the cluster: they used to be
/// dropped, so a database lost its data on every restart and Redis ran without its password.
/// </summary>
public sealed class KubernetesCommandAndVolumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static KubernetesDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<KubernetesDeploymentTarget>.Instance) { Processes = fake };

    /// <summary>A postgres container with <paramref name="extra"/> (JSON members) and a secret password parameter.</summary>
    private static AspireManifest Manifest(string extra) => JsonSerializer.Deserialize<AspireManifest>($$"""
        {
          "resources": {
            "pg-password": {
              "type": "parameter.v0",
              "value": "{pg-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "pg": {
              "type": "container.v0",
              "image": "docker.io/library/postgres:17",
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } },
              {{extra}}
            }
          }
        }
        """)!;

    private static EnvironmentConfig Config(SecretBackendType backend = SecretBackendType.Inline)
    {
        var config = Fixtures.KubernetesConfig();
        config.Parameters["pg-password"] = "S3cret-pw";
        config.Secrets.Backend = backend;
        return config;
    }

    private static async Task<KubernetesServiceManifest> GenerateAsync(AspireManifest manifest, EnvironmentConfig config)
        => (await new KubernetesManifestGenerator().GenerateAsync(manifest, config, KubernetesDeploymentTarget.GetConfig(config), Ct))
            .Single(s => s.ServiceName == "pg");

    // ── command and args ─────────────────────────────────────────────────────

    [Fact]
    public async Task EntrypointAndArgs_ReplaceTheImagesOwn_WithDollarsEscaped()
    {
        var svc = await GenerateAsync(Manifest("""
            "entrypoint": "/bin/sh",
            "args": ["-c", "echo $(date) $HOME", "{pg.bindings.tcp.targetPort}"]
            """), Config());

        svc.Command.ShouldBe(["/bin/sh"]);
        // Kubernetes reads $(NAME) as an env var and $$ as $: the shell gets the text as written.
        svc.Args.ShouldBe(["-c", "echo $$(date) $$HOME", "5432"]);
    }

    [Theory]
    [InlineData(SecretBackendType.Inline)]
    [InlineData(SecretBackendType.KubernetesSecret)]
    public async Task AnArgumentHoldingASecret_IsAnEnvVar_NotWrittenIntoTheDeployment(SecretBackendType backend)
    {
        using var dir = new TempDir();
        var svc = await GenerateAsync(Manifest("""
            "args": ["--password", "pw={pg-password.value}"]
            """), Config(backend));

        svc.Args.ShouldBe(["--password", "$(DEPLOYIFY_ARG_1)"]);
        svc.SecretEnv.ShouldContainKey("DEPLOYIFY_ARG_1");

        var files = await new KubernetesManifestGenerator().WriteYamlAsync(svc, dir.Path, Ct);
        var deployment = File.ReadAllText(files.Single(f => f.EndsWith("deployment.yaml", StringComparison.Ordinal)));
        deployment.ShouldNotContain("S3cret-pw");
        deployment.ShouldContain("$(DEPLOYIFY_ARG_1)");
    }

    [Fact]
    public async Task ASecretArgument_OfAProjectOnTheVaultBackend_IsRefused()
    {
        // The Vault agent renders secrets into a file, so $(NAME) would reach the app as it is.
        var manifest = Manifest("""
            "args": ["{pg-password.value}"]
            """);
        manifest.Resources["pg"].Type = "project.v0";
        manifest.Resources["pg"].Path = "Pg/Pg.csproj";

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => GenerateAsync(manifest, Config(SecretBackendType.Vault)));

        ex.Message.ShouldContain("holds a secret");
    }

    // ── volumes ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Volumes_AreClaims_WithTheirSizeAndClass_AndAnUnnamedOneGetsAStableName()
    {
        var config = Config();
        config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(new
        {
            namespacePrefix = "test",
            defaultVolumeSize = "2Gi",
            storageClassName = "standard",
            volumes = new { pgdata = new { size = "20Gi", storageClassName = "fast" } }
        });

        var svc = await GenerateAsync(Manifest("""
            "volumes": [
              { "name": "pgdata", "target": "/var/lib/postgresql/data", "readOnly": false },
              { "target": "/scratch" },
              { "name": "init", "target": "/docker-entrypoint-initdb.d", "readOnly": true }
            ]
            """), config);

        svc.Volumes.ShouldBe(
        [
            new KubernetesVolume("pgdata", "pgdata", "/var/lib/postgresql/data", false, "20Gi", "fast"),
            new KubernetesVolume("pg-volume-2", "pg-volume-2", "/scratch", false, "2Gi", "standard"),
            new KubernetesVolume("init", "init", "/docker-entrypoint-initdb.d", true, "2Gi", "standard")
        ]);
    }

    [Fact]
    public void ALongVolumeName_IsShortened_WithAHashOfTheWholeName()
    {
        var a = KubernetesManifestGenerator.ClaimName("My.Very.Long.AppHost.Name-0123456789abcdef-postgres-server-primary-data-a");
        var b = KubernetesManifestGenerator.ClaimName("My.Very.Long.AppHost.Name-0123456789abcdef-postgres-server-primary-data-b");

        a.Length.ShouldBeLessThanOrEqualTo(63);
        a.ShouldNotBe(b);
        a.ShouldStartWith("my-very-long-apphost-name-");
    }

    [Fact]
    public async Task AVolumeWithoutATarget_IsAnError()
        => (await Should.ThrowAsync<InvalidOperationException>(() => GenerateAsync(Manifest("""
            "volumes": [ { "name": "pgdata" } ]
            """), Config()))).Message.ShouldContain("no target path");

    [Fact]
    public async Task AWritableVolume_MeansOneReplica_ReplacedNotRolled()
    {
        var config = Config();
        config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(new { namespacePrefix = "test", defaultReplicas = 3 });
        var manifest = Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" } ]
            """);

        var svc = await GenerateAsync(manifest, config);

        svc.Replicas.ShouldBe(1);
        svc.HasWritableVolume.ShouldBeTrue();
        KubernetesManifestGenerator.Render(svc).Single(f => f.FileName == "deployment.yaml").Content.ShouldContain("type: Recreate");
    }

    [Fact]
    public async Task AReadOnlyVolume_KeepsTheDefaultReplicas()
    {
        var config = Config();
        config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(new { namespacePrefix = "test", defaultReplicas = 3 });

        var svc = await GenerateAsync(Manifest("""
            "volumes": [ { "name": "conf", "target": "/conf", "readOnly": true } ]
            """), config);

        svc.Replicas.ShouldBe(3);
        KubernetesManifestGenerator.Render(svc).Single(f => f.FileName == "deployment.yaml").Content.ShouldNotContain("Recreate");
    }

    [Fact]
    public async Task ACountAboveOne_WithAWritableVolume_IsRefused()
    {
        var config = Config();
        config.ServiceOverrides["pg"] = new ServiceOverride { Count = 2 };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => GenerateAsync(Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" } ]
            """), config));

        ex.Message.ShouldContain("serviceOverrides.pg.count");
    }

    [Fact]
    public async Task ARemovedVolume_StopsBeingApplied()
    {
        using var dir = new TempDir();
        var generator = new KubernetesManifestGenerator();
        var with = await GenerateAsync(Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" }, { "name": "old", "target": "/old" } ]
            """), Config());
        await generator.WriteYamlAsync(with, dir.Path, Ct);
        File.Exists(Path.Combine(dir.Path, "pg", "volume-old.yaml")).ShouldBeTrue();

        var without = await GenerateAsync(Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" } ]
            """), Config());
        await generator.WriteYamlAsync(without, dir.Path, Ct);

        File.Exists(Path.Combine(dir.Path, "pg", "volume-old.yaml")).ShouldBeFalse();
        File.Exists(Path.Combine(dir.Path, "pg", "volume-pgdata.yaml")).ShouldBeTrue();
    }

    [Fact]
    public async Task CanaryAndBlueGreen_AreRefused_ForAServiceWithAWritableVolume()
    {
        var manifest = Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" } ]
            """);

        var reason = await Target(new FakeProcessRunner()).GetStrategyUnsupportedReasonAsync(
            manifest, Config(), "pg", new RolloutStrategy(RolloutStrategyKind.Canary, [], TimeSpan.Zero, TimeSpan.Zero), Ct);

        reason.ShouldNotBeNull();
        reason.ShouldContain("pgdata");
    }

    // ── destroy and prune ────────────────────────────────────────────────────

    private static string Namespaces(params (string Name, string Service, bool DataOnly)[] namespaces)
        => JsonSerializer.Serialize(new
        {
            kind = "List",
            items = namespaces.Select(n => new
            {
                kind = "Namespace",
                metadata = new
                {
                    name = n.Name,
                    labels = n.DataOnly
                        ? new System.Collections.Generic.Dictionary<string, string>
                        {
                            ["app.kubernetes.io/managed-by"] = "deployify", ["deployify/service"] = n.Service, ["deployify/data-only"] = "true"
                        }
                        : new System.Collections.Generic.Dictionary<string, string>
                        {
                            ["app.kubernetes.io/managed-by"] = "deployify", ["deployify/service"] = n.Service
                        }
                }
            })
        });

    private static FakeProcessRunner ClusterWithClaims(params (string Name, string Service, bool DataOnly)[] namespaces)
        => new FakeProcessRunner()
            .When(["get", "namespaces"], new ProcessResult(0, Namespaces(namespaces), ""))
            .When(["get", "persistentvolumeclaims"], new ProcessResult(0, "pgdata", ""));

    [Fact]
    public async Task Delete_WithoutVolumes_KeepsTheClaims_AndMarksTheNamespaceDataOnly()
    {
        var fake = ClusterWithClaims(("test-pg", "pg", false));

        await Target(fake).DeleteServiceAsync(Fixtures.KubernetesConfig(), "pg", new DeleteOptions(), Ct);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("namespace") && c.Args.Contains("delete"));
        var workloads = fake.Single("delete", "deployments,services,jobs,configmaps,secrets,serviceaccounts,ingresses");
        workloads.Args.ShouldNotContain(a => a.Contains("persistentvolumeclaims"));
        var mark = fake.Calls.Single(c => c.Stdin is { } s && s.Contains("\"kind\":\"Namespace\""));
        mark.Stdin!.ShouldContain("\"deployify/data-only\":\"true\"");
    }

    [Fact]
    public async Task Delete_WithVolumes_DeletesTheNamespace_ClaimsAndAll()
    {
        var fake = ClusterWithClaims(("test-pg", "pg", false));

        await Target(fake).DeleteServiceAsync(Fixtures.KubernetesConfig(), "pg", new DeleteOptions { RemoveVolumes = true }, Ct);

        fake.Single("delete", "namespace", "test-pg");
    }

    [Fact]
    public async Task ADataOnlyNamespace_IsNotADeployedService()
    {
        var fake = ClusterWithClaims(("test-api", "api", false), ("test-pg", "pg", true));

        var managed = await Target(fake).ListManagedAsync(Fixtures.KubernetesConfig(), Ct);

        managed.Select(m => m.Name).ShouldBe(["api"]);
    }

    [Fact]
    public async Task DestroyWithVolumes_RemovesTheDataOnlyNamespaces_AndWithoutLeavesThem()
    {
        var keep = ClusterWithClaims(("test-pg", "pg", true));
        (await Target(keep).DestroyEnvironmentAsync(Fixtures.KubernetesConfig(), new DeleteOptions(), Ct)).ShouldBeEmpty();
        keep.Calls.ShouldNotContain(c => c.Args.Contains("delete"));

        var remove = ClusterWithClaims(("test-pg", "pg", true));
        var removed = await Target(remove).DestroyEnvironmentAsync(Fixtures.KubernetesConfig(), new DeleteOptions { RemoveVolumes = true }, Ct);

        removed.Single().ShouldContain("test-pg");
        remove.Single("delete", "namespace", "test-pg");
    }

    [Fact]
    public async Task DeployingAgain_TakesTheDataOnlyMarkOff()
    {
        using var dir = new TempDir();
        var manifest = Manifest("""
            "volumes": [ { "name": "pgdata", "target": "/data" } ]
            """);
        var config = Config();
        var fake = new FakeProcessRunner().When(["get", "namespace", "test-pg"], new ProcessResult(0,
            """{"kind":"Namespace","metadata":{"name":"test-pg","labels":{"app.kubernetes.io/managed-by":"deployify","deployify/service":"pg","deployify/data-only":"true"}}}""", ""));
        var target = Target(fake);
        await target.PlanAsync(manifest, config, dir.Path, Ct);

        var results = await target.ApplyAsync(manifest, config, dir.Path, Ct);

        results.Single().Success.ShouldBeTrue(results.Single().Error);
        var relabel = fake.Calls.Single(c => c.Args.Contains("--server-side") && c.Stdin is { } s && s.Contains("\"kind\":\"Namespace\""));
        relabel.Stdin!.ShouldNotContain("data-only");
        relabel.Stdin!.ShouldContain("\"deployify/service\":\"pg\"");
    }

    // ── Dapr ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AGrpcApp_TellsDaprItsPortAndProtocol()
    {
        using var dir = new TempDir();
        var manifest = Manifest("\"args\": []");
        manifest.Resources["pg"].Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080 }, ["grpc"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http2", TargetPort = 5000 } };
        manifest.Resources["pg"].Annotations = new() { ["dapr/enabled"] = "true", ["dapr/app-protocol"] = "grpc" };

        var files = await new KubernetesManifestGenerator().WriteYamlAsync(await GenerateAsync(manifest, Config()), dir.Path, Ct);

        var deployment = File.ReadAllText(files.Single(f => f.EndsWith("deployment.yaml", StringComparison.Ordinal)));
        deployment.ShouldMatch("dapr.io/app-port: [\"']5000[\"']");
        deployment.ShouldMatch("dapr.io/app-protocol: [\"']?grpc[\"']?");
    }
}
