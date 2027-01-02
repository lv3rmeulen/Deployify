using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.Services;
using Deployify.Core.State;
using Deployify.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Hosting.Tests;

/// <summary>
/// Runs the real Aspire pipeline in-process (what <c>aspire do deployify-deploy</c> runs), with
/// Deployify's target swapped for a fake.
/// </summary>
public sealed class AspireDeployPipelineTests : IDisposable
{
    private readonly string _appHost = Directory.CreateTempSubdirectory("deployify-hosting-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_appHost, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void RunMode_KeepsTheResourceOutOfTheModel()
    {
        var builder = CreateBuilder([]);

        builder.AddDeployify();

        builder.Resources.OfType<DeployifyEnvironmentResource>().ShouldBeEmpty();
    }

    [Fact]
    public void PublishMode_AddsAStepRequiredByDeploy_AndPinsTheOutputPath()
    {
        var builder = CreateBuilder(["--operation", "publish"]);

        var deployify = builder.AddDeployify("prod");

        deployify.Resource.StepName.ShouldBe("prod-deploy");
        deployify.Resource.Annotations.OfType<PipelineStepAnnotation>().ShouldHaveSingleItem();
        deployify.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().ShouldHaveSingleItem();
        builder.Configuration["Pipeline:OutputPath"].ShouldBe(Path.Combine(_appHost, "aspire-output"));
    }

    [Fact]
    public void PublishMode_LeavesAnExplicitOutputPathAlone()
    {
        var builder = CreateBuilder(["--operation", "publish", "--output-path", "/somewhere/else"]);

        builder.AddDeployify();

        builder.Configuration["Pipeline:OutputPath"].ShouldBe("/somewhere/else");
    }

    [Fact]
    public async Task DeployStep_ReadsTheAspireManifest_AndAppliesWithDeployify()
    {
        var ct = TestContext.Current.CancellationToken;
        var apiProject = WriteProject("Api");
        await WriteStateAsync(ct);
        var target = FakeTarget();

        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddDotnetProject("api", apiProject);
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        // Aspire's publish-manifest step wrote the manifest where the step looked for it.
        File.Exists(Path.Combine(_appHost, "aspire-output", "aspire-manifest.json")).ShouldBeTrue();

        // Deployify got the project with an absolute path, published it, then planned and applied.
        await target.Received(1).PublishAsync(
            Arg.Is<AspireManifest>(m => m.Resources["api"].Path == apiProject),
            Arg.Is<EnvironmentConfig>(c => c.ImageTag == "build-42"),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        await target.Received(1).PlanAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await target.Received(1).ApplyAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // The Deployify resource itself is not in the manifest it deployed.
        var manifest = target.ReceivedCalls().Select(c => c.GetArguments().FirstOrDefault()).OfType<AspireManifest>().First();
        manifest.Resources.Keys.ShouldBe(["api"]);

        // The deployment was recorded in Deployify's state, as 'deployify apply' would.
        await using var state = new StateSession(_appHost, "staging", config: null);
        var inventory = await state.Inventory.LoadAsync(ct);
        inventory.Services.Select(x => x.Name).ShouldBe(["api"]);
    }

    [Fact]
    public async Task DeployStep_StillReadsAProjectAddedWithTheObsoleteAddProject()
    {
        // Apps migrate to AddDotnetProject at their own pace; their manifests must keep deploying.
        var ct = TestContext.Current.CancellationToken;
        var apiProject = WriteProject("Api");
        await WriteStateAsync(ct);
        var target = FakeTarget();

        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
#pragma warning disable CS0618 // Obsolete since Aspire 17: the point of this test.
        builder.AddProject("api", apiProject);
#pragma warning restore CS0618
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        await target.Received(1).PublishAsync(
            Arg.Is<AspireManifest>(m => m.Resources["api"].Path == apiProject && m.Resources["api"].IsBuiltImage),
            Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await target.Received(1).ApplyAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeployStep_WithoutApproval_FailsBeforeChangingAnything()
    {
        var ct = TestContext.Current.CancellationToken;
        var apiProject = WriteProject("Api");
        await WriteStateAsync(ct);
        var target = FakeTarget();

        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        var logs = new CapturingLoggerProvider();
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        builder.AddDotnetProject("api", apiProject);
        // A fixed tag, so the run doesn't depend on finding a commit SHA.
        builder.AddDeployify(configure: o => o.ImageTag = "build-42").Resource.ConfigureServices =
            s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        // The host logs the failed step and stops; it doesn't rethrow.
        await RunAsync(builder, ct);

        logs.Messages.ShouldContain(m => m.Contains("Step 'deployify-deploy' failed") && m.Contains("Deployify__AutoApprove"));
        await target.Received(1).PlanAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await target.DidNotReceiveWithAnyArgs().PublishAsync(default!, default!, default!, ct);
        await target.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default!, ct);
    }

    [Fact]
    public async Task DeployStep_WithRequireDigest_AndImagesPublishedElsewhere_StopsWhenNoDigestIsRecorded()
    {
        var ct = TestContext.Current.CancellationToken;
        var apiProject = WriteProject("Api");
        await WriteStateAsync(ct);
        var target = FakeTarget();

        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        var logs = new CapturingLoggerProvider();
        builder.Services.AddSingleton<ILoggerProvider>(logs);
        builder.AddDotnetProject("api", apiProject);
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.Publish = false;
            o.ImageTag = "build-42";
            o.RequireDigest = true;
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        logs.Messages.ShouldContain(m => m.Contains("Step 'deployify-deploy' failed") && m.Contains("no published digest for tag build-42"));
        await target.DidNotReceiveWithAnyArgs().PlanAsync(default!, default!, default!, ct);
        await target.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default!, ct);
    }

    [Fact]
    public async Task DeployStep_RunsWhatAServiceWaitsForToComplete_AsARunOnceJob_BeforeApplying()
    {
        var ct = TestContext.Current.CancellationToken;
        var apiProject = WriteProject("Api");
        var migrationsProject = WriteProject("Migrations");
        await WriteStateAsync(ct);
        var target = FakeTarget(runsJobs: true);
        var calls = new List<string>();
        ((IJobTarget)target).RunJobAsync(default!, ct).ReturnsForAnyArgs(ci =>
        {
            calls.Add("run " + ci.Arg<JobRunRequest>().Job);
            return JobRunResult.Succeeded("migrations-1");
        });
        target.ApplyAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                calls.Add("apply");
                return (IReadOnlyList<DeploymentResult>)[new DeploymentResult { ServiceName = "api", Success = true }];
            });

        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        var migrations = builder.AddDotnetProject("migrations", migrationsProject);
        builder.AddDotnetProject("api", apiProject).WaitForCompletion(migrations);
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        // The manifest carries the AppHost's waits, so Deployify's own CLI sees them too.
        var json = await File.ReadAllTextAsync(Path.Combine(_appHost, "aspire-output", "aspire-manifest.json"), ct);
        json.ShouldContain("\"deployify.v0\"");
        json.ShouldContain("\"completion\"");

        calls.ShouldBe(["run migrations", "apply"]);
        // Its image is built like the api's, but it is a job, not a service, when applied.
        await target.Received(1).PublishAsync(
            Arg.Is<AspireManifest>(m => m.Resources["migrations"].IsBuiltImage && m.Resources["migrations"].IsJob),
            Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await target.Received(1).ApplyAsync(
            Arg.Is<AspireManifest>(m => !m.Resources["migrations"].IsDeployable && !m.Resources.ContainsKey("deployify")),
            Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsKubernetesService_ReachesTheTarget_ThroughTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct);
        var target = FakeTarget();
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddKubernetesEnvironment("k8s"); // Aspire refuses PublishAsKubernetesService without one
        builder.AddDotnetProject("api", WriteProject("Api")).PublishAsKubernetesService(_ => { });
        builder.AddDotnetProject("worker", WriteProject("Worker"));
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        AspireCustomizations.Has(manifest.Resources["api"], AspireCustomizations.Kubernetes).ShouldBeTrue();
        AspireCustomizations.Has(manifest.Resources["worker"], AspireCustomizations.Kubernetes).ShouldBeFalse();
    }

    [Fact]
    public async Task ComposeSettings_ReachTheTarget_ThroughTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct);
        var target = FakeTarget();
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddDockerComposeEnvironment("dc"); // Aspire refuses PublishAsDockerComposeService without one
        builder.AddContainer("web", "nginx", "1")
            .PublishAsDockerComposeService((_, service) => service.User = "1")
            .WithDeployifyCompose(compose => compose.Labels["traefik.enable"] = "true")
            .WithDeployifyCompose(compose =>
            {
                compose.Memory = "512m";
                compose.Service["cap_drop"] = new System.Text.Json.Nodes.JsonArray("ALL");
            });
        builder.AddContainer("plain", "nginx", "1");
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        var settings = Deployify.Target.Compose.ComposeServiceSettings.FromManifest(manifest.Resources["web"])!;
        settings.Labels.ShouldBe(new Dictionary<string, string> { ["traefik.enable"] = "true" });
        settings.Memory.ShouldBe("512m");
        settings.Service["cap_drop"]!.ToJsonString().ShouldBe("[\"ALL\"]");
        AspireCustomizations.Has(manifest.Resources["web"], AspireCustomizations.Compose).ShouldBeTrue();
        Deployify.Target.Compose.ComposeServiceSettings.FromManifest(manifest.Resources["plain"]).ShouldBeNull();
        AspireCustomizations.Has(manifest.Resources["plain"], AspireCustomizations.Compose).ShouldBeFalse();
    }

    [Fact]
    public async Task SettingsPerTargetAndProbes_ReachTheTarget_ThroughTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        // A parameter only these settings use needs a value like any other.
        await WriteStateAsync(ct, new() { ["domain"] = "shop.example.com" });
        var target = FakeTarget();
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        var domain = builder.AddParameter("domain", "shop.example.com");
        builder.AddDotnetProject("api", WriteProject("Api"))
            .WithHttpEndpoint(name: "web")
#pragma warning disable ASPIREPROBES001
            .WithHttpProbe(ProbeType.Readiness, "/ready", failureThreshold: 7, endpointName: "web")
#pragma warning restore ASPIREPROBES001
            .WithDeployifyContainerApp(app =>
            {
                app.Cpu = 1;
                app.AddCustomDomain(domain);
            })
            .WithDeployifyContainerApp(app => app.MaxReplicas = 10)
            .WithDeployifyKubernetes(k8s => k8s.MemoryLimit = "1Gi")
            .WithDeployifyKubernetes(k8s => k8s.AddHost(domain, "/api"))
            .WithDeployifyKubernetes(k8s => k8s.Autoscaling = new() { MaxReplicas = 10 })
            .WithDeployifyKubernetes(k8s => k8s.Pod["priorityClassName"] = "high");
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        var settings = Deployify.Target.AzureContainerApps.AcaServiceSettings.FromManifest(manifest.Resources["api"])!;
        settings.Cpu.ShouldBe(1);
        settings.MaxReplicas.ShouldBe(10);
        settings.CustomDomains!.ShouldHaveSingleItem().Name.ShouldBe("{domain.value}");

        var kubernetes = Deployify.Target.Kubernetes.KubernetesServiceSettings.FromManifest(manifest.Resources["api"])!;
        kubernetes.MemoryLimit.ShouldBe("1Gi");
        kubernetes.Hosts!.ShouldHaveSingleItem().ToString().ShouldBe("{domain.value}/api");
        kubernetes.Autoscaling!.MaxReplicas.ShouldBe(10);
        kubernetes.Pod["priorityClassName"]!.ToString().ShouldBe("high");

        var probe = ResourceProbe.Read(manifest.Resources["api"]).ShouldHaveSingleItem();
        (probe.Type, probe.Endpoint, probe.Path, probe.FailureThreshold).ShouldBe(("readiness", "web", "/ready", 7));
    }

    [Fact]
    public async Task Replicas_ReachTheTarget_ThroughTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct);
        var target = FakeTarget();
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddDotnetProject("api", WriteProject("Api")).WithReplicas(2).WithReplicas(3);
        builder.AddDotnetProject("worker", WriteProject("Worker"));
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        ResourceReplicas.Read(manifest.Resources["api"]).ShouldBe(3);
        ResourceReplicas.Read(manifest.Resources["worker"]).ShouldBeNull("the AppHost gives none, so the target's default counts");
    }

    [Fact]
    public async Task OtlpExporters_ReachTheTarget_ThroughTheManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct);
        var target = FakeTarget();
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddDotnetProject("api", WriteProject("Api"));
        builder.AddContainer("node", "example/node", "1").WithOtlpExporter();
        builder.AddContainer("browser", "example/browser", "1").WithOtlpExporter(OtlpProtocol.HttpProtobuf);
        builder.AddContainer("cache", "redis", "8");
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        string? Otlp(string name) => manifest.Resources[name].Annotations?.GetValueOrDefault(TargetSettings.Annotation(DashboardTelemetry.ManifestKey));
        Otlp("api").ShouldBe("\"grpc\"");
        Otlp("node").ShouldBe("\"grpc\"");
        Otlp("browser").ShouldBe("\"http\"");
        Otlp("cache").ShouldBeNull("it exports nothing");
    }

    [Fact]
    public async Task ContainerFiles_ReachTheTarget_WithSecretsAsPlaceholders()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct, new() { ["password"] = "of this environment" });
        var target = FakeTarget();
        var onDisk = Path.Combine(_appHost, "realm.json");
        await File.WriteAllTextAsync(onDisk, "{ \"realm\": \"shop\" }", ct);
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        var password = builder.AddParameter("password", "Sup3rSecret", secret: true);
        builder.AddContainer("web", "nginx", "1")
            .WithEnvironment("PASSWORD", password)
            .WithContainerFiles("/etc/web/",
            [
                new ContainerFile { Name = "web.conf", Contents = "password Sup3rSecret; {web.value}" },
                new ContainerDirectory
                {
                    Name = "conf.d", Owner = 7,
                    Entries = [new ContainerFile { Name = "a.conf", Contents = "a", Mode = UnixFileMode.UserRead }]
                }
            ], defaultOwner: 101, defaultGroup: 102)
            .WithContainerFiles("/import", [new ContainerFile { Name = "realm.json", SourcePath = onDisk }])
            .WithContainerFiles("/broken", (_, _) => throw new InvalidOperationException("no luck"));
        builder.AddContainer("local", "nginx", "1").ExcludeFromManifest()
            .WithContainerFiles("/x", (_, _) => throw new InvalidOperationException("not deployed, so never asked"));
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var manifest = (AspireManifest)target.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "ApplyAsync").GetArguments()[0]!;
        var set = ContainerFiles.Read(manifest.Resources["web"])!;
        set.Files.Select(f => (f.Path, f.Content, f.Mode, f.Uid, f.Gid)).ShouldBe(
        [
            ("/etc/web/web.conf", "password {password.value}; {{web.value}}", "0644", 101, 102),
            ("/etc/web/conf.d/a.conf", "a", "0400", 7, 102),
            ("/import/realm.json", "{ \"realm\": \"shop\" }", "0644", 0, 0)
        ]);
        set.Problems.ShouldHaveSingleItem().ShouldBe("the files for /broken are left out: no luck.");
    }

    [Fact]
    public async Task AScheduledJob_ReachesTheTarget_AfterTheServices()
    {
        var ct = TestContext.Current.CancellationToken;
        await WriteStateAsync(ct);
        var target = FakeTarget(schedulesJobs: true);
        ((IScheduledJobTarget)target).DeployScheduledJobAsync(default!, ct).ReturnsForAnyArgs(JobRunResult.Succeeded(null));
        var builder = CreateBuilder(["--operation", "publish", "--step", "deployify-deploy"]);
        builder.AddDotnetProject("api", WriteProject("Api"));
        builder.AddDotnetProject("cleanup", WriteProject("Cleanup")).WithDeployifySchedule("0 3 * * *");
        builder.AddDeployify(configure: o =>
        {
            o.AutoApprove = true;
            o.ImageTag = "build-42";
        }).Resource.ConfigureServices = s => s.AddSingleton<IDeploymentTargetFactory>(new DeploymentTargetFactory([target]));

        await RunAsync(builder, ct);

        var calls = target.ReceivedCalls().Where(c => c.GetMethodInfo().Name is "ApplyAsync" or "DeployScheduledJobAsync").ToList();
        calls.Select(c => c.GetMethodInfo().Name).ShouldBe(["ApplyAsync", "DeployScheduledJobAsync"]);
        ((AspireManifest)calls[0].GetArguments()[0]!).Resources["cleanup"].IsDeployable.ShouldBeFalse("it isn't a service");
        var request = (ScheduledJobRequest)calls[1].GetArguments()[0]!;
        (request.Job, request.Schedule).ShouldBe(("cleanup", "0 3 * * *"));
    }

    [Fact]
    public void AScheduleThatIsntOne_IsAnErrorInTheAppHost()
        => Should.Throw<ArgumentException>(() => CreateBuilder([]).AddDotnetProject("cleanup", WriteProject("Cleanup")).WithDeployifySchedule("daily"))
            .Message.ShouldContain("cron");

    [Fact]
    public async Task ContainerAppSettings_WithoutAddDeployify_AreAnError()
    {
        var builder = CreateBuilder(["--operation", "publish", "--step", "publish-manifest", "--output-path", Path.Combine(_appHost, "out")]);
        builder.AddDotnetProject("api", WriteProject("Api")).WithDeployifyContainerApp(app => app.Cpu = 1);

        (await Should.ThrowAsync<Exception>(() => RunAsync(builder, TestContext.Current.CancellationToken))).Message.ShouldContain("AddDeployify");
    }

    /// <summary>Otherwise Aspire and Deployify would each create the storage account.</summary>
    [Theory]
    [InlineData("AzureContainerApps", false)]
    [InlineData("Compose", true)]
    public async Task AzureResources_AreLeftToDeployify_OnlyWhereItCreatesThem(string environmentTarget, bool aspireCreatesThem)
    {
        var ct = TestContext.Current.CancellationToken;
        await new StateManager(new SecretRegistry()).SaveFileAsync(new DeployifyStateFile
        {
            ActiveEnvironment = "staging",
            Environments = new Dictionary<string, EnvironmentConfig> { ["staging"] = new() { Target = DeploymentTargetType.TryParse(environmentTarget, out var target) ? target : throw new ArgumentException(environmentTarget) } }
        }, _appHost, ct);
        var output = Path.Combine(_appHost, "out");
        var builder = CreateBuilder(["--operation", "publish", "--step", "publish-manifest", "--output-path", output]);
        builder.AddDotnetProject("api", WriteProject("Api")).WithReference(builder.AddAzureStorage("storage").AddBlobs("blobs"));
        builder.AddDeployify();
        List<PipelineStep> steps = [];
        builder.Pipeline.AddPipelineConfiguration(context =>
        {
            steps = [.. context.Steps];
            return Task.CompletedTask;
        });

        await RunAsync(builder, ct);

        string[] required = [.. steps.Where(s => s.RequiredBySteps.Contains("deploy")).Select(s => s.Name).Distinct()];
        required.ShouldContain("deployify-deploy");
        required.Contains("provision-azure-bicep-resources").ShouldBe(aspireCreatesThem);
        required.Contains("create-provisioning-context").ShouldBe(aspireCreatesThem);
        steps.ShouldContain(s => s.Name == "provision-storage", "asking for it by name still works");
        File.Exists(Path.Combine(output, "storage.module.bicep")).ShouldBeTrue();
    }

    private IDistributedApplicationBuilder CreateBuilder(string[] args)
        => DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = args,
            ProjectDirectory = _appHost,
            DisableDashboard = true
        });

    private static async Task RunAsync(IDistributedApplicationBuilder builder, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        await using var app = builder.Build();
        await app.RunAsync(timeout.Token);
    }

    private string WriteProject(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_appHost, "..", Path.GetFileName(_appHost) + "-" + name)).FullName;
        var path = Path.Combine(dir, name + ".csproj");
        File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        return path;
    }

    private Task WriteStateAsync(CancellationToken ct, Dictionary<string, string>? parameters = null)
        => new StateManager(new SecretRegistry()).SaveFileAsync(new DeployifyStateFile
        {
            ActiveEnvironment = "staging",
            Environments = new Dictionary<string, EnvironmentConfig>
            {
                ["staging"] = new() { Target = DeploymentTargetType.Compose, Parameters = parameters ?? [] }
            }
        }, _appHost, ct);

    private static IDeploymentTarget FakeTarget(bool runsJobs = false, bool schedulesJobs = false)
    {
        var target = schedulesJobs ? Substitute.For<IDeploymentTarget, IScheduledJobTarget>()
            : runsJobs ? Substitute.For<IDeploymentTarget, IJobTarget>() : Substitute.For<IDeploymentTarget>();
        target.TargetType.Returns(DeploymentTargetType.Compose);
        target.DisplayName.Returns("Fake Compose");
        target.ExplainAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<AspireManifest>().Resources.Keys.Select(k => new ServiceExplanation { Name = k }).ToList());
        target.GetDependenciesAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<CancellationToken>()).Returns([]);
        target.PlanAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PlanResult { ToCreate = ["api"] });
        target.ApplyAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => (IReadOnlyList<DeploymentResult>)[new DeploymentResult { ServiceName = "api", Success = true }]);
        target.PublishAsync(Arg.Any<AspireManifest>(), Arg.Any<EnvironmentConfig>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        return target;
    }
}
