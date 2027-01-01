using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Nomad.Api;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>What the generated job file says (the job API's JSON).</summary>
public sealed class JobFileContentTests
{
    private readonly JobGenerator _sut = new(NullLogger<JobGenerator>.Instance);

    private async Task<NomadJobJson> JobAsync(AspireManifest manifest, EnvironmentConfig config, string? name = null)
    {
        using var dir = new TempDir();
        var jobs = await _sut.GenerateAsync(manifest, config, TestContext.Current.CancellationToken);
        var job = name is null ? jobs[0] : jobs.Single(j => j.Name == name);
        return await NomadJobJson.ReadAsync(await _sut.WriteJobAsync(job, config, dir.Path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task File_IsAJobRequest_NamedAfterTheJob()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig();
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, TestContext.Current.CancellationToken);

        var path = await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken);

        System.IO.Path.GetFileName(path).ShouldBe("myapp.nomad.json");
        var job = await NomadJobJson.ReadAsync(path);
        ((string?)job.Job["ID"]).ShouldBe("myapp");
        ((string?)job.Job["Name"]).ShouldBe("myapp");
        ((string?)job.Group["Name"]).ShouldBe("myapp");
        ((string?)job.Job["Meta"]![NomadClient.ManagedMetaKey]).ShouldBe("true");
    }

    [Fact]
    public async Task Write_RemovesTheJobsOldHclFile()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig();
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("myapp"), config, TestContext.Current.CancellationToken);
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(dir.Path, "myapp.job.hcl"), "job \"myapp\" {}", TestContext.Current.CancellationToken);
        await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(dir.Path, "other.job.hcl"), "job \"other\" {}", TestContext.Current.CancellationToken);

        await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken);

        System.IO.File.Exists(System.IO.Path.Combine(dir.Path, "myapp.job.hcl")).ShouldBeFalse();
        System.IO.File.Exists(System.IO.Path.Combine(dir.Path, "other.job.hcl")).ShouldBeTrue();
    }

    /// <summary>Redis as Aspire writes it: a shell reads the password from the environment.</summary>
    private const string RedisManifest = """
        {
          "resources": {
            "cache-password": {
              "type": "parameter.v0", "value": "{cache-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "cache": {
              "type": "container.v0", "image": "docker.io/library/redis:7.4", "entrypoint": "/bin/sh",
              "args": ["-c", "redis-server --requirepass $REDIS_PASSWORD"],
              "env": { "REDIS_PASSWORD": "{cache-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } }
            }
          }
        }
        """;

    [Theory]
    [InlineData(ContainerRuntime.Docker)]
    [InlineData(ContainerRuntime.Podman)]
    public async Task AContainersEntrypoint_ReplacesTheImages_AndGetsTheArgs(ContainerRuntime runtime)
    {
        // Without it the image's own entrypoint got "-c", and Aspire's Redis didn't start.
        var config = Fixtures.NomadConfig();
        config.ContainerRuntime = runtime;
        config.Parameters["cache-password"] = "hunter2";

        var job = await JobAsync(JsonSerializer.Deserialize<AspireManifest>(RedisManifest)!, config);

        NomadJobJson.Strings(job.Config()["entrypoint"]).ShouldBe(["/bin/sh"]);
        NomadJobJson.Strings(job.Config()["args"]).ShouldBe(["-c", "redis-server --requirepass $REDIS_PASSWORD"]);
        job.Text.ShouldNotContain("hunter2");
    }

    [Fact]
    public async Task WithoutAnEntrypoint_TheImagesIsKept()
        => (await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig())).Config().ContainsKey("entrypoint").ShouldBeFalse();

    [Fact]
    public async Task ShellSyntaxInArgs_ReachesTheShell_AndNomadFillsInWhatItKnows()
    {
        var manifest = JsonSerializer.Deserialize<AspireManifest>("""
            {
              "resources": {
                "app": {
                  "type": "container.v0", "image": "app:1", "entrypoint": "/bin/sh",
                  "args": ["-c", "serve --port ${PORT:-8080} --name ${NAME}", "%{http_code}"],
                  "env": { "NAME": "x" }
                }
              }
            }
            """)!;

        var job = await JobAsync(manifest, Fixtures.NomadConfig());

        NomadJobJson.Strings(job.Config()["args"]).ShouldBe(["-c", "serve --port $${PORT:-8080} --name ${NAME}", "%%{http_code}"]);
    }

    [Fact]
    public async Task Driver_IsDocker()
        => ((string?)(await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig())).Task()["Driver"]).ShouldBe("docker");

    [Fact]
    public async Task Driver_IsPodman_WhenRuntimeIsPodman()
    {
        var config = Fixtures.NomadConfig();
        config.ContainerRuntime = ContainerRuntime.Podman;

        ((string?)(await JobAsync(Fixtures.SingleService(), config)).Task()["Driver"]).ShouldBe("podman");
    }

    [Fact]
    public async Task Driver_IsRawExec_WhenModeIsRawExec()
        => ((string?)(await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec))).Task()["Driver"])
            .ShouldBe("raw_exec");

    [Fact]
    public async Task RawExec_UsesCommandNotImage()
    {
        var job = await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec));

        job.Config().ContainsKey("command").ShouldBeTrue();
        job.Config().ContainsKey("image").ShouldBeFalse();
    }

    [Fact]
    public async Task RawExec_HasNoDaprSidecar()
    {
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.DeployDapr = true;

        (await JobAsync(Fixtures.SingleService(), config)).Text.ShouldNotContain("daprio/daprd");
    }

    [Fact]
    public async Task Network_HasADynamicPortPerBinding_MappedToTheContainerPort()
    {
        var job = await JobAsync(Fixtures.SimpleManifest(), Fixtures.NomadConfig(), "api");

        ((string?)job.Network!["Mode"]).ShouldBe("host");
        job.Network.ContainsKey("ReservedPorts").ShouldBeFalse();
        var ports = job.Network["DynamicPorts"]!.AsArray();
        ports.Select(p => ((string)p!["Label"]!, (int)p["To"]!)).ShouldBe([("http", 8080), ("https", 8443)]);
        ports.ShouldAllBe(p => !p!.AsObject().ContainsKey("Value"));

        // Docker maps them; the container has its own network, not the host's.
        job.Config().ContainsKey("network_mode").ShouldBeFalse();
        NomadJobJson.Strings(job.Config()["ports"]).ShouldBe(["http", "https"]);
    }

    [Fact]
    public async Task Service_RegistersEachHostPortAsATag()
        => NomadJobJson.Strings((await JobAsync(Fixtures.SimpleManifest(), Fixtures.NomadConfig(), "api")).Service!["Tags"])
            .ShouldBe(["deployify-port-http=${NOMAD_HOST_PORT_http}", "deployify-port-https=${NOMAD_HOST_PORT_https}"]);

    [Fact]
    public async Task InternalHostNetwork_TakesThePortsNotMarkedExternal()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Bindings!["http"].IsExternal = true;
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Nomad), "nomad", new
        {
            datacenters = new[] { "dc1" }, deploymentMode = "Docker", internalHostNetwork = "private"
        });

        var ports = (await JobAsync(manifest, config, "api")).Network!["DynamicPorts"]!.AsArray();

        ports.Single(p => (string)p!["Label"]! == "http")!.AsObject().ContainsKey("HostNetwork").ShouldBeFalse();
        ((string?)ports.Single(p => (string)p!["Label"]! == "https")!["HostNetwork"]).ShouldBe("private");
    }

    [Fact]
    public async Task WithoutServiceRegistration_PortsAreFixed_OnTheHostsNetwork()
    {
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Nomad), "nomad", new
        {
            datacenters = new[] { "dc1" }, deploymentMode = "Docker", registerServices = false
        });

        var job = await JobAsync(Fixtures.SimpleManifest(), config, "api");

        job.Network!["ReservedPorts"]!.AsArray().Select(p => (int)p!["Value"]!).ShouldBe([8080, 8443]);
        job.Network.ContainsKey("DynamicPorts").ShouldBeFalse();
        ((string?)job.Config()["network_mode"]).ShouldBe("host");
    }

    [Fact]
    public async Task FixedPorts_KeepsFixedPortsOnTheHostsNetwork()
    {
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Nomad), "nomad", new
        {
            datacenters = new[] { "dc1" }, deploymentMode = "Docker", fixedPorts = true
        });

        var job = await JobAsync(Fixtures.SimpleManifest(), config, "api");

        job.Network!["ReservedPorts"]!.AsArray().Select(p => (int)p!["Value"]!).ShouldBe([8080, 8443]);
        ((string?)job.Config()["network_mode"]).ShouldBe("host");
        job.Service!.ContainsKey("Tags").ShouldBeFalse();
    }

    [Theory]
    [InlineData("Docker", true, true, false)]
    [InlineData("Docker", false, false, false)]
    [InlineData("Docker", true, false, true)]
    [InlineData("RawExec", true, false, false)]
    public async Task EndpointsOnTheSameContainerPort_ReserveAFixedPortOnce(string mode, bool register, bool @fixed, bool dapr)
    {
        // Nomad refuses a job that reserves a port twice.
        var config = Fixtures.WithTargetConfig(Fixtures.DefaultConfig(DeploymentTargetType.Nomad), "nomad", new
        {
            datacenters = new[] { "dc1" }, deploymentMode = mode, registerServices = register, fixedPorts = @fixed
        });
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Bindings = new()
        {
            ["dns"] = new AspireBinding { Scheme = "udp", Protocol = "udp", TargetPort = 5300 },
            ["dns-tcp"] = new AspireBinding { Scheme = "tcp", Protocol = "tcp", TargetPort = 5300 },
            ["admin"] = new AspireBinding { Scheme = "tcp", Protocol = "tcp", TargetPort = 8080 },
            ["http"] = new AspireBinding { Scheme = "http", Protocol = "tcp", TargetPort = 8080 }
        };
        if (dapr)
        {
            manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        }

        var job = await JobAsync(manifest, config);

        var ports = job.Network!["ReservedPorts"]!.AsArray().Select(p => ((string)p!["Label"]!, (int)p["Value"]!)).ToList();
        ports.Where(p => !p.Item1.StartsWith("dapr_")).ShouldBe([("dns", 5300), ("http", 8080)]);
        ports.Select(p => p.Item2).ShouldBeUnique();
        if (register)
        {
            ((string?)job.Service!["PortLabel"]).ShouldBe("http"); // the label that is left is the one the service names
        }
    }

    [Fact]
    public async Task AServiceWithADaprSidecar_KeepsFixedPortsOnTheHostsNetwork()
    {
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };

        var job = await JobAsync(manifest, Fixtures.NomadConfig());

        job.Network!["ReservedPorts"]!.AsArray().Select(p => ((string)p!["Label"]!, (int)p["Value"]!))
            .ShouldBe([("http", 8080), ("dapr_http", 3500), ("dapr_grpc", 50001), ("dapr_metrics", 9090)]);
        ((string?)job.Config()["network_mode"]).ShouldBe("host");
        job.Service!.ContainsKey("Tags").ShouldBeFalse();
    }

    [Fact]
    public async Task DaprSidecars_OnTheHostNetwork_EachGetTheirOwnPorts_AndTellTheAppWhichOnes()
    {
        var manifest = Fixtures.SimpleManifest();
        foreach (var name in new[] { "api", "worker" })
        {
            manifest.Resources[name].Annotations = new() { ["dapr/enabled"] = "true" };
        }

        var api = await JobAsync(manifest, Fixtures.NomadConfig(), "api");
        var worker = await JobAsync(manifest, Fixtures.NomadConfig(), "worker");

        NomadJobJson.Strings(api.Config("api-dapr")["args"]).ShouldBe(
        [
            "./daprd", "--app-id", "api", "--dapr-http-port", "3500", "--dapr-grpc-port", "50001",
            "--metrics-port", "9090", "--log-level", "info", "--app-port", "8080"
        ]);
        NomadJobJson.Strings(worker.Config("worker-dapr")["args"]).ShouldContain("3501");
        NomadJobJson.Strings(worker.Config("worker-dapr")["args"]).ShouldContain("50002");
        NomadJobJson.Strings(worker.Config("worker-dapr")["args"]).ShouldContain("9091");
        worker.Network!["ReservedPorts"]!.AsArray().Select(p => (int)p!["Value"]!).ShouldContain(3501);
        ((string?)api.Env()!["DAPR_HTTP_PORT"]).ShouldBe("3500");
        ((string?)worker.Env()!["DAPR_HTTP_PORT"]).ShouldBe("3501");
        ((string?)worker.Env()!["DAPR_GRPC_PORT"]).ShouldBe("50002");
    }

    [Fact]
    public async Task DaprPorts_TheAppHostGives_AreKept_AndTheAppsOwnSettingWins()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Annotations = new()
        {
            ["dapr/enabled"] = "true", [DaprConstants.HttpPortAnnotation] = "3500", [DaprConstants.GrpcPortAnnotation] = "50001"
        };
        manifest.Resources["worker"].Annotations = new() { ["dapr/enabled"] = "true" };
        var config = Fixtures.NomadConfig();
        config.ServiceOverrides["api"] = new ServiceOverride { Env = new() { ["DAPR_HTTP_PORT"] = "4000" } };

        var api = await JobAsync(manifest, config, "api");
        var worker = await JobAsync(manifest, config, "worker");

        NomadJobJson.Strings(api.Config("api-dapr")["args"]).ShouldContain("3500");
        NomadJobJson.Strings(worker.Config("worker-dapr")["args"]).ShouldContain("3501");
        ((string?)api.Env()!["DAPR_HTTP_PORT"]).ShouldBe("4000");
    }

    [Fact]
    public async Task DaprComponents_NextToTheStateFile_AreShippedWithTheJob_AsTheyAre()
    {
        using var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "components"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "components", "pubsub.yaml"), "kind: Component # {{ .Not }}\r\nspec: {}\r\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "components", "notes.txt"), "skipped", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "dapr.yaml"), "kind: Configuration\n", TestContext.Current.CancellationToken);
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        var config = Fixtures.NomadConfig();
        config.StateDirectory = dir.Path;
        config.Dapr.ComponentsPath = "components";
        config.Dapr.ConfigPath = "./dapr.yaml";

        var job = await JobAsync(manifest, config);

        var templates = job.Task("api-dapr")["Templates"]!.AsArray();
        templates.Select(t => (string)t!["DestPath"]!).ShouldBe(["local/dapr/components/pubsub.yaml", "local/dapr/config.yaml"]);
        ((string)templates[0]!["EmbeddedTmpl"]!).ShouldBe("kind: Component # {{ .Not }}\nspec: {}\n");
        ((string?)templates[0]!["LeftDelim"]).ShouldNotBeNull().ShouldNotContain("{{");
        var args = NomadJobJson.Strings(job.Config("api-dapr")["args"]);
        args.ShouldContain(DaprSidecar.ComponentsFolder);
        args.ShouldContain(DaprSidecar.ConfigFile);
        job.Config("api-dapr").ContainsKey("mount").ShouldBeFalse();
    }

    [Fact]
    public async Task AMissingDaprComponentsFolder_IsAnError()
    {
        using var dir = new TempDir();
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        var config = Fixtures.NomadConfig();
        config.StateDirectory = dir.Path;
        config.Dapr.ComponentsPath = "./components";

        (await Should.ThrowAsync<InvalidOperationException>(() => _sut.GenerateAsync(manifest, config, TestContext.Current.CancellationToken)))
            .Message.ShouldContain("./components");
    }

    [Theory]
    [InlineData(ContainerRuntime.Docker)]
    [InlineData(ContainerRuntime.Podman)]
    public async Task DaprComponents_AtANodePath_AreMountedReadOnly(ContainerRuntime runtime)
    {
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        var config = Fixtures.NomadConfig();
        config.ContainerRuntime = runtime;
        config.Dapr.ComponentsPath = "/etc/dapr/components";

        var job = await JobAsync(manifest, config);

        var sidecar = job.Config("api-dapr");
        NomadJobJson.Strings(sidecar["args"]).ShouldContain("/etc/dapr/components");
        job.Task("api-dapr").ContainsKey("Templates").ShouldBeFalse();
        if (runtime == ContainerRuntime.Podman)
        {
            NomadJobJson.Strings(sidecar["volumes"]).ShouldBe(["/etc/dapr/components:/etc/dapr/components:ro"]);
        }
        else
        {
            var mount = sidecar["mount"]!.AsArray().Single()!;
            ((string?)mount["type"]).ShouldBe("bind");
            ((string?)mount["source"]).ShouldBe("/etc/dapr/components");
            ((bool?)mount["readonly"]).ShouldBe(true);
        }
    }

    [Fact]
    public async Task CanaryAndBlueGreen_AreRefused_OnFixedHostPorts()
    {
        var manifest = Fixtures.SingleService("api");
        var target = new NomadDeploymentTarget(_sut, NSubstitute.Substitute.For<Deployify.Core.Interfaces.IPublisher>(),
            NullLogger<NomadDeploymentTarget>.Instance, NullLoggerFactory.Instance);
        var canary = new RolloutStrategy(
            RolloutStrategyKind.Canary, [], System.TimeSpan.FromMinutes(1), System.TimeSpan.FromMinutes(5));
        var ct = TestContext.Current.CancellationToken;

        (await target.GetStrategyUnsupportedReasonAsync(manifest, Fixtures.NomadConfig(), "api", canary, ct)).ShouldBeNull();

        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true" };
        (await target.GetStrategyUnsupportedReasonAsync(manifest, Fixtures.NomadConfig(), "api", canary, ct))
            .ShouldNotBeNull().ShouldContain("fixed host ports (8080)");
    }
    [Fact]
    public async Task Count_ComesFromTheServiceOverride()
    {
        var config = Fixtures.NomadConfig();
        config.ServiceOverrides["myapp"] = new ServiceOverride { Count = 4 };

        ((int?)(await JobAsync(Fixtures.SingleService("myapp"), config)).Group["Count"]).ShouldBe(4);
    }

    [Fact]
    public async Task Env_HoldsTheServicesVariables()
    {
        var env = (await JobAsync(Fixtures.SimpleManifest(), Fixtures.NomadConfig(), "api")).Env();

        env.ShouldNotBeNull();
        ((string?)env["ASPNETCORE_ENVIRONMENT"]).ShouldBe("Production");
    }

    [Fact]
    public async Task Env_IsLeftOut_WhenThereAreNoVariables()
        => (await JobAsync(Fixtures.SingleService("worker"), Fixtures.NomadConfig())).Env().ShouldBeNull();

    [Fact]
    public async Task Env_KeepsValuesExactly_WithoutHclEscaping()
    {
        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].Env = new() { ["V"] = "a \"b\" ${c} %{d} \\e" };

        ((string?)(await JobAsync(manifest, Fixtures.NomadConfig())).Env()!["V"]).ShouldBe("a \"b\" ${c} %{d} \\e");
    }

    [Fact]
    public async Task RegistryPassword_InTheJobSpec_IsAPlaceholderOnDisk()
    {
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.TargetConfig["nomad"] = JsonSerializer.SerializeToElement(
            new NomadTargetConfig { RegistryUsername = "bob", RegistryPassword = "s3cr3t-\"pw", RegistryAuth = RegistryAuthMode.JobSpec },
            TargetConfigJsonOptions.Default);

        var job = await JobAsync(Fixtures.SingleService("api"), config);

        var auth = job.Config()["auth"]!.AsArray().Single()!;
        ((string?)auth["username"]).ShouldBe("bob");
        ((string?)auth["password"]).ShouldBe(NomadJobFile.RegistryPasswordPlaceholder);
        ((string?)auth["server_address"]).ShouldBe("https://reg.io");
        job.Text.ShouldNotContain("s3cr3t");
    }

    [Fact]
    public async Task RegistryPassword_InTheJobSpec_IsSwappedIn_WhenTheFileIsRead()
    {
        using var dir = new TempDir();
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.TargetConfig["nomad"] = JsonSerializer.SerializeToElement(
            new NomadTargetConfig { RegistryUsername = "bob", RegistryPassword = "s3cr3t-\"pw", RegistryAuth = RegistryAuthMode.JobSpec },
            TargetConfigJsonOptions.Default);
        var jobs = await _sut.GenerateAsync(Fixtures.SingleService("api"), config, TestContext.Current.CancellationToken);
        var path = await _sut.WriteJobAsync(jobs[0], config, dir.Path, TestContext.Current.CancellationToken);

        var (id, job) = await NomadJobFile.ReadAsync(path, "s3cr3t-\"pw", TestContext.Current.CancellationToken);

        id.ShouldBe("api");
        ((string?)job["TaskGroups"]![0]!["Tasks"]![0]!["Config"]!["auth"]![0]!["password"]).ShouldBe("s3cr3t-\"pw");
        job.ToJsonString().ShouldNotContain(NomadJobFile.RegistryPasswordPlaceholder);
    }


    [Fact]
    public async Task RegistryPassword_IsReadByTheTask_FromASecret_AndNeverInTheJob()
    {
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.TargetConfig["nomad"] = JsonSerializer.SerializeToElement(
            new NomadTargetConfig { RegistryUsername = "bob", RegistryPassword = "s3cr3t" }, TargetConfigJsonOptions.Default);

        var job = await JobAsync(Fixtures.SingleService("api"), config);

        var auth = job.Config()["auth"]!.AsArray().Single()!;
        ((string?)auth["username"]).ShouldBe("bob");
        ((string?)auth["password"]).ShouldBe("${secret.registry.password}");
        var secret = job.Task()["Secrets"]!.AsArray().Single()!;
        ((string?)secret["Name"]).ShouldBe("registry");
        ((string?)secret["Provider"]).ShouldBe("nomad");
        ((string?)secret["Path"]).ShouldBe("nomad/jobs/api/api");
        job.Text.ShouldNotContain("s3cr3t");
        job.Text.ShouldNotContain(NomadJobFile.RegistryPasswordPlaceholder);
    }

    [Fact]
    public async Task RegistryAuth_FromTheClients_LeavesTheAuthBlockOut()
    {
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.TargetConfig["nomad"] = JsonSerializer.SerializeToElement(
            new NomadTargetConfig { RegistryUsername = "bob", RegistryPassword = "s3cr3t", RegistryAuth = RegistryAuthMode.Client },
            TargetConfigJsonOptions.Default);

        var job = await JobAsync(Fixtures.SingleService("api"), config);

        job.Config().ContainsKey("auth").ShouldBeFalse();
        job.Task().ContainsKey("Secrets").ShouldBeFalse();
    }
    [Fact]
    public async Task Image_HasTheTag()
    {
        var config = Fixtures.NomadConfig();
        config.ContainerRegistry = "reg.io/myapp";
        config.ImageTag = "v2";

        ((string?)(await JobAsync(Fixtures.SingleService("api"), config)).Config()["image"]).ShouldBe("reg.io/myapp/api:v2");
    }

    [Fact]
    public async Task Type_IsService()
        => ((string?)(await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig())).Job["Type"]).ShouldBe("service");

    [Fact]
    public async Task Datacenters_ComeFromConfig()
        => NomadJobJson.Strings((await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig(dc: "eu-west-1"))).Job["Datacenters"])
            .ShouldBe(["eu-west-1"]);

    [Fact]
    public async Task Namespace_ComesFromConfig()
        => ((string?)(await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig(ns: "staging"))).Job["Namespace"]).ShouldBe("staging");

    [Fact]
    public async Task Durations_AreNanoseconds()
    {
        var job = await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig());

        ((long?)job.Group["Update"]!["MinHealthyTime"]).ShouldBe(NomadJobJson.Seconds(30));
        ((long?)job.Group["Update"]!["HealthyDeadline"]).ShouldBe(NomadJobJson.Seconds(600));
        ((long?)job.Group["Update"]!["ProgressDeadline"]).ShouldBe(NomadJobJson.Seconds(900));
        ((long?)job.Check!["Interval"]).ShouldBe(NomadJobJson.Seconds(10));
        ((long?)job.Check["Timeout"]).ShouldBe(NomadJobJson.Seconds(2));
        ((long?)job.Check["CheckRestart"]!["Grace"]).ShouldBe(NomadJobJson.Seconds(600));
    }

    [Fact]
    public async Task UpdateTimings_ComeFromConfig_AndUnsetOnesKeepTheirDefaults()
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse(
            """{ "datacenters": ["dc1"], "update": { "healthyDeadline": "20m", "progressDeadline": "1h" } }""").RootElement.Clone();

        var update = (await JobAsync(Fixtures.SingleService(), config)).Group["Update"]!;

        ((long?)update["MinHealthyTime"]).ShouldBe(NomadJobJson.Seconds(30));
        ((long?)update["HealthyDeadline"]).ShouldBe(NomadJobJson.Seconds(1200));
        ((long?)update["ProgressDeadline"]).ShouldBe(NomadJobJson.Seconds(3600));
    }

    [Fact]
    public async Task Resources_ComeFromTheServicesSettings()
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse(
            """{ "datacenters": ["dc1"], "defaultCpu": 300, "services": { "api": { "memory": 1024, "memoryMax": 2048 } } }""").RootElement.Clone();

        var resources = (await JobAsync(Fixtures.SingleService("api"), config)).Task()["Resources"]!;

        ((int?)resources["CPU"]).ShouldBe(300);
        ((int?)resources["MemoryMB"]).ShouldBe(1024);
        ((int?)resources["MemoryMaxMB"]).ShouldBe(2048);
    }

    [Fact]
    public async Task DaprSidecarResources_ComeFromTheTargetsDaprDefaults_AndTheServicesDaprSettings()
    {
        var manifest = Fixtures.SimpleManifest();
        foreach (var name in new[] { "api", "worker" })
        {
            manifest.Resources[name].Annotations = new() { ["dapr/enabled"] = "true" };
        }

        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse(
            """{ "datacenters": ["dc1"], "defaultDaprMemory": 96, "services": { "api": { "memory": 1024, "dapr": { "cpu": 200, "memoryMax": 256 } } } }""")
            .RootElement.Clone();

        var api = (await JobAsync(manifest, config, "api")).Task("api-dapr")["Resources"]!;
        var worker = (await JobAsync(manifest, config, "worker")).Task("worker-dapr")["Resources"]!;

        // The service's own memory isn't its sidecar's.
        ((int?)api["CPU"], (int?)api["MemoryMB"], (int?)api["MemoryMaxMB"]).ShouldBe((200, 96, 256));
        ((int?)worker["CPU"], (int?)worker["MemoryMB"]).ShouldBe((50, 96));
        worker.AsObject().ContainsKey("MemoryMaxMB").ShouldBeFalse();
    }

    [Fact]
    public async Task Resources_LeaveOutMemoryMax_WhenItIsntSet()
        => (await JobAsync(Fixtures.SingleService(), Fixtures.NomadConfig())).Task()["Resources"]!.AsObject()
            .ContainsKey("MemoryMaxMB").ShouldBeFalse();

    /// <summary>A DNS server with the given endpoints, in order.</summary>
    private static AspireManifest Dns(params string[] protocols) => JsonSerializer.Deserialize<AspireManifest>($$"""
        { "resources": { "dns": { "type": "container.v0", "image": "coredns:1", "bindings": {
          {{string.Join(",", protocols.Select(p => $$"""
              "{{p}}": { "scheme": "{{p}}", "protocol": "{{p}}", "transport": "{{p}}", "targetPort": {{(p == "udp" ? 53 : 9153)}} }
              """))}} } } } }
        """)!;

    [Fact]
    public async Task AServiceWithOnlyUdpPorts_IsRegisteredWithoutACheck()
    {
        var service = (await JobAsync(Dns("udp"), Fixtures.NomadConfig())).Service!;

        ((string?)service["PortLabel"]).ShouldBe("udp");
        service.ContainsKey("Checks").ShouldBeFalse();
    }

    [Fact]
    public async Task AServiceWithUdpAndTcpPorts_IsCheckedOnItsTcpPort()
    {
        var service = (await JobAsync(Dns("udp", "tcp"), Fixtures.NomadConfig())).Service!;

        ((string?)service["PortLabel"]).ShouldBe("tcp");
        ((string?)service["Checks"]!.AsArray().ShouldHaveSingleItem()!["Type"]).ShouldBe("tcp");
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("http", "tcp")] // it speaks no HTTP
    [InlineData("tcp", "tcp")]
    public async Task HealthCheckType_AppliesToAServiceWithoutAnHttpEndpoint(string type, string? expected)
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse($$"""{ "datacenters": ["dc1"], "healthCheckType": "{{type}}" }""").RootElement.Clone();

        ((string?)(await JobAsync(Dns("tcp"), config)).Service!["Checks"]?[0]!["Type"]).ShouldBe(expected);
    }

    [Theory]
    [InlineData("", 600)]
    [InlineData(""", "update": { "healthyDeadline": "20m", "progressDeadline": "30m" }""", 1200)]
    [InlineData(""", "healthCheckGrace": "1m30s" """, 90)]
    [InlineData(""", "healthCheckGrace": "0s" """, 0)]
    public async Task FailedChecks_DontRestartATask_BeforeItsHealthyDeadline_OrTheGraceSet(string settings, int seconds)
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse($$"""{ "datacenters": ["dc1"]{{settings}} }""").RootElement.Clone();

        var restart = (await JobAsync(Dns("tcp"), config)).Check!["CheckRestart"]!;

        ((long)restart["Grace"]!).ShouldBe(NomadJobJson.Seconds(seconds));
        ((int)restart["Limit"]!).ShouldBe(3);
    }

    [Theory]
    [InlineData("90")]
    [InlineData("-1s")]
    public async Task AHealthCheckGrace_NomadWouldTurnDown_NamesTheSetting(string grace)
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse($$"""{ "datacenters": ["dc1"], "healthCheckGrace": "{{grace}}" }""").RootElement.Clone();

        (await Should.ThrowAsync<FormatException>(() => JobAsync(Dns("tcp"), config))).Message.ShouldStartWith("healthCheckGrace");
    }

    [Fact]
    public async Task AMistypedHealthCheckType_IsAnError_EvenWithoutAnHttpService()
    {
        var manifest = Fixtures.SingleService();
        foreach (var binding in manifest.Resources.Values.Where(r => r.Bindings is not null).SelectMany(r => r.Bindings!.Values))
        {
            binding.Protocol = "tcp";
            binding.Scheme = "tcp";
        }

        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse("""{ "datacenters": ["dc1"], "healthCheckType": "htpp" }""").RootElement.Clone();

        (await Should.ThrowAsync<FormatException>(() => JobAsync(manifest, config))).Message.ShouldContain("'htpp'");
    }

    [Fact]
    public async Task UpdateTimings_ThatNomadWouldTurnDown_AreAnErrorThatNamesTheSetting()
    {
        var config = Fixtures.NomadConfig();
        config.TargetConfig["nomad"] = JsonDocument.Parse(
            """{ "datacenters": ["dc1"], "update": { "healthyDeadline": "20m" } }""").RootElement.Clone();

        // The progress deadline (15m by default) must outlast the healthy deadline.
        var ex = await Should.ThrowAsync<FormatException>(() => JobAsync(Fixtures.SingleService(), config));
        ex.Message.ShouldContain("update.progressDeadline");
    }

    [Fact]
    public async Task AGrpcApp_IsCalledOverGrpc_OnItsGrpcEndpoint()
    {
        var manifest = Fixtures.SimpleManifest();
        manifest.Resources["api"].Bindings = new() { ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", TargetPort = 8080 }, ["grpc"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http2", TargetPort = 5000 } };
        manifest.Resources["api"].Annotations = new() { ["dapr/enabled"] = "true", ["dapr/app-protocol"] = "grpc" };

        var args = NomadJobJson.Strings((await JobAsync(manifest, Fixtures.NomadConfig(), "api")).Config("api-dapr")["args"]).ToList();

        args[args.IndexOf("--app-port") + 1].ShouldBe("5000");
        args[args.IndexOf("--app-protocol") + 1].ShouldBe("grpc");
    }
}
