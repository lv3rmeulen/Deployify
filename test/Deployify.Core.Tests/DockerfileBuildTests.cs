using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.Services;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

/// <summary>
/// Dockerfile builds (<c>dockerfile.v0</c>, and <c>container.v1</c> with a <c>build</c> section)
/// are built and pushed by Deployify like projects, and every pushed image's digest is recorded.
/// </summary>
public sealed class DockerfileBuildTests
{
    private const string Digest = PublishedImagesTests.Digest;

    private static AspireManifest Parse(string json) => JsonSerializer.Deserialize<AspireManifest>(json)!;

    // ── Manifest model ──────────────────────────────────────────────────────

    [Fact]
    public void DockerfileV0_IsABuild_WithItsBuildArgs()
    {
        var r = Parse("""
            { "resources": { "web": { "type": "dockerfile.v0", "path": "../web/Dockerfile", "context": "../web",
                                      "buildArgs": { "NODE_VERSION": "22" } } } }
            """).Resources["web"];

        r.DockerfileBuild.ShouldNotBeNull();
        r.DockerfileBuild.Context.ShouldBe("../web");
        r.DockerfileBuild.Dockerfile.ShouldBe("../web/Dockerfile");
        r.DockerfileBuild.Args["NODE_VERSION"].ShouldBe("22");
        r.IsBuiltImage.ShouldBeTrue();
        r.IsDeployable.ShouldBeTrue();
        r.IsProject.ShouldBeFalse();
    }

    [Fact]
    public void ContainerV1_WithABuildSection_IsABuild_EvenWithAnImage()
    {
        var r = Parse("""
            { "resources": { "go": { "type": "container.v1", "image": "goapp:latest",
                                     "build": { "context": "../go", "dockerfile": "../go/Dockerfile.release",
                                                "args": { "GO_VERSION": "1.22" },
                                                "secrets": { "TOKEN": { "type": "env", "value": "{token.value}" } } } } } }
            """).Resources["go"];

        r.DockerfileBuild!.Dockerfile.ShouldBe("../go/Dockerfile.release");
        r.DockerfileBuild.Args["GO_VERSION"].ShouldBe("1.22");
        r.DockerfileBuild.Secrets.ShouldBe([new BuildSecret("TOKEN", BuildSecretKind.Env, "env", "{token.value}", null)]);
        r.IsBuiltImage.ShouldBeTrue();
    }

    [Fact]
    public void BuildSecrets_AreReadByType()
    {
        var secrets = Parse("""
            { "resources": { "go": { "type": "container.v1",
                                     "build": { "context": "go",
                                                "secrets": { "TOKEN": { "type": "env", "value": "{token.value}" },
                                                             "netrc": { "type": "file", "source": "../.netrc" },
                                                             "odd": { "type": "vault" } } } } } }
            """).Resources["go"].DockerfileBuild!.Secrets;

        secrets.Select(s => (s.Name, s.Kind)).ShouldBe(
            [("TOKEN", BuildSecretKind.Env), ("netrc", BuildSecretKind.File), ("odd", BuildSecretKind.Unknown)]);
        secrets[1].Source.ShouldBe("../.netrc");
        secrets[2].Type.ShouldBe("vault");
    }

    [Fact]
    public void ContainerWithAnImageOnly_IsNotABuild()
    {
        var r = Parse("""{ "resources": { "cache": { "type": "container.v0", "image": "docker.io/library/redis:7" } } }""").Resources["cache"];

        r.DockerfileBuild.ShouldBeNull();
        r.IsBuiltImage.ShouldBeFalse();
        r.IsDeployable.ShouldBeTrue();
    }

    [Fact]
    public void BuildFields_SurviveCopy()
    {
        var r = Parse("""
            { "resources": { "web": { "type": "dockerfile.v0", "path": "w/Dockerfile", "context": "w", "buildArgs": { "A": "1" } } } }
            """).Resources["web"];

        r.Copy().DockerfileBuild.ShouldBe(r.DockerfileBuild, new DockerfileBuildComparer());
    }

    [Fact]
    public void BuildPaths_AreMadeAbsolute_FromTheManifestFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "app");
        var manifestDir = Path.Combine(root, "AppHost", "deployify-output");
        var manifest = Parse("""
            { "resources": {
                "web": { "type": "dockerfile.v0", "path": "../../web/Dockerfile", "context": "../../web" },
                "go":  { "type": "container.v1", "build": { "context": "../../go", "dockerfile": "../../go/Dockerfile",
                         "secrets": { "netrc": { "type": "file", "source": "../../.netrc" } } } },
                "api": { "type": "project.v0", "path": "../../Api/Api.csproj" } } }
            """).WithBuildPathsRelativeTo(manifestDir);

        manifest.Resources["web"].DockerfileBuild!.Context.ShouldBe(Path.Combine(root, "web"));
        manifest.Resources["web"].DockerfileBuild!.Dockerfile.ShouldBe(Path.Combine(root, "web", "Dockerfile"));
        manifest.Resources["go"].DockerfileBuild!.Context.ShouldBe(Path.Combine(root, "go"));
        manifest.Resources["go"].DockerfileBuild!.Secrets.Single().Source.ShouldBe(Path.Combine(root, ".netrc"));
        manifest.Resources["api"].Path.ShouldBe("../../Api/Api.csproj"); // project paths are resolved by the publisher
    }

    /// <summary>Compose mounts bind mounts from wherever it runs, so they must not stay relative to the manifest.</summary>
    [Fact]
    public void BindMountSources_AreMadeAbsolute_FromTheManifestFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "app");
        var manifestDir = Path.Combine(root, "AppHost", "deployify-output");
        var absolute = Path.Combine(root, "already-absolute");
        var manifest = Parse($$"""
            { "resources": { "pg": { "type": "container.v0", "image": "postgres:17", "bindMounts": [
                { "source": "../../init", "target": "/docker-entrypoint-initdb.d", "readOnly": true },
                { "source": {{JsonSerializer.Serialize(absolute)}}, "target": "/other", "readOnly": false } ] } } }
            """).WithBindMountsRelativeTo(manifestDir);

        var mounts = manifest.Resources["pg"].ExtensionData!["bindMounts"].EnumerateArray().ToList();
        mounts[0].GetProperty("source").GetString().ShouldBe(Path.Combine(root, "init"));
        mounts[0].GetProperty("target").GetString().ShouldBe("/docker-entrypoint-initdb.d");
        mounts[0].GetProperty("readOnly").GetBoolean().ShouldBeTrue();
        mounts[1].GetProperty("source").GetString().ShouldBe(absolute);
    }

    // ── Build command ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("linux", "x64", "linux/amd64")]
    [InlineData("linux", "arm64", "linux/arm64")]
    [InlineData("linux", "arm", "linux/arm/v7")]
    [InlineData("Linux", "X86", "linux/386")]
    [InlineData("windows", "x64", "windows/amd64")]
    public void Platform_MapsDotnetNames(string os, string arch, string expected)
        => DockerfileBuildCommands.Platform(os, arch).ShouldBe(expected);

    [Fact]
    public void BuildArgs_AreOneListItemEach_InAStableOrder()
    {
        var build = new DockerfileBuild("/src/web", "/src/web/Dockerfile", new System.Collections.Generic.Dictionary<string, string>
        {
            ["B"] = "two words", ["A"] = "1"
        }, []);

        DockerfileBuildCommands.BuildArgs(build, "reg/web:v1", "linux", "x64").ShouldBe(
        [
            "build", "--platform", "linux/amd64", "-f", "/src/web/Dockerfile", "-t", "reg/web:v1",
            "--build-arg", "A=1", "--build-arg", "B=two words", "/src/web"
        ]);
    }

    [Fact]
    public void BuildArgs_PassSecretsByIdOnly_TheirValuesThroughTheEnvironment()
    {
        var build = new DockerfileBuild("/src/web", "/src/web/Dockerfile", new System.Collections.Generic.Dictionary<string, string>(), []);
        var inputs = Inputs(build.Context,
            secrets: [new BuildSecret("NPM_TOKEN", BuildSecretKind.Env, "env", "{npm-token.value}", null)],
            parameters: new() { ["npm-token"] = "s3cret" });

        var args = DockerfileBuildCommands.BuildArgs(build, "reg/web:v1", "linux", "x64", inputs);

        args.ShouldBe(
        [
            "build", "--platform", "linux/amd64", "-f", "/src/web/Dockerfile", "-t", "reg/web:v1",
            "--secret", "id=NPM_TOKEN,env=DEPLOYIFY_BUILD_SECRET_0", "/src/web"
        ]);
        args.ShouldNotContain(a => a.Contains("s3cret"));
        inputs.Environment.ShouldBe(new System.Collections.Generic.Dictionary<string, string?> { ["DEPLOYIFY_BUILD_SECRET_0"] = "s3cret" });
    }

    [Fact]
    public void BuildArgs_PassAFileSecretByPath_QuotingACommaInIt()
    {
        using var dir = new TempDir();
        var file = Path.Combine(dir.Path, "a,b.netrc");
        File.WriteAllText(file, "machine x");
        var build = new DockerfileBuild(dir.Path, Path.Combine(dir.Path, "Dockerfile"), new System.Collections.Generic.Dictionary<string, string>(), []);
        var inputs = Inputs(dir.Path, secrets: [new BuildSecret("netrc", BuildSecretKind.File, "file", null, file)]);

        DockerfileBuildCommands.BuildArgs(build, "web:v1", "linux", "x64", inputs).ShouldContain($"id=netrc,\"src={file}\"");
        inputs.Environment.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{ "type": "vault" }""", "type 'vault'")]
    [InlineData("""{ "type": "env" }""", "has no value")]
    [InlineData("""{ "type": "file" }""", "names no file")]
    [InlineData("""{ "type": "file", "source": "/nowhere/.netrc" }""", "does not exist")]
    public void EnsureBuildable_RefusesASecretItCantPass(string secret, string message)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "Dockerfile"), "FROM scratch\n");
        var build = new DockerfileBuild(dir.Path, Path.Combine(dir.Path, "Dockerfile"),
            new System.Collections.Generic.Dictionary<string, string>(),
            [BuildSecret.Read("TOKEN", JsonDocument.Parse(secret).RootElement.Clone())]);

        Should.Throw<InvalidOperationException>(() => DockerfileBuildCommands.EnsureBuildable("go", build))
            .Message.ShouldContain(message);
    }

    [Fact]
    public void EnsureBuildable_AcceptsBuildSecretsAndArgsFromParameters()
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "Dockerfile"), "FROM scratch\n");
        DockerfileBuildCommands.EnsureBuildable("go", new DockerfileBuild(dir.Path, Path.Combine(dir.Path, "Dockerfile"),
            new System.Collections.Generic.Dictionary<string, string> { ["V"] = "{ver.value}" },
            [new BuildSecret("TOKEN", BuildSecretKind.Env, "env", "{token.value}", null)]));
    }

    // ── Resolving build arguments and secrets ───────────────────────────────

    private const string Parameters = """
        "npm-token": { "type": "parameter.v0", "value": "{npm-token.inputs.value}",
                       "inputs": { "value": { "type": "string", "secret": true } } },
        "version":   { "type": "parameter.v0", "value": "{version.inputs.value}",
                       "inputs": { "value": { "type": "string" } } },
        "label":     { "type": "value.v0", "value": "v{version.value}" },
        "db":        { "type": "container.v0", "image": "postgres", "connectionString": "Host=db",
                       "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 5432 } } }
        """;

    private static DockerfileBuildInputs Inputs(string context,
        System.Collections.Generic.Dictionary<string, string>? args = null,
        System.Collections.Generic.IReadOnlyList<BuildSecret>? secrets = null,
        System.Collections.Generic.Dictionary<string, string>? parameters = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
        => Resolve(context, args, secrets, parameters, logger).GetAwaiter().GetResult();

    private static Task<DockerfileBuildInputs> Resolve(string context,
        System.Collections.Generic.Dictionary<string, string>? args = null,
        System.Collections.Generic.IReadOnlyList<BuildSecret>? secrets = null,
        System.Collections.Generic.Dictionary<string, string>? parameters = null,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var manifest = Parse($$"""{ "resources": { {{Parameters}} } }""");
        var build = new DockerfileBuild(context, Path.Combine(context, "Dockerfile"), args ?? [], secrets ?? []);
        return DockerfileBuildInputs.ResolveAsync("web", build, manifest,
            new Deployify.Core.Expressions.DictionaryParameterSource(parameters ?? []),
            logger ?? NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Resolve_FillsBuildArgsFromParametersAndValues()
    {
        var inputs = await Resolve("/src", args: new() { ["VERSION"] = "{version.value}", ["LABEL"] = "{label.value}", ["MODE"] = "prod" },
            parameters: new() { ["version"] = "1.2" });

        inputs.Args.ShouldBe(new System.Collections.Generic.Dictionary<string, string>
        {
            ["VERSION"] = "1.2", ["LABEL"] = "v1.2", ["MODE"] = "prod"
        });
    }

    [Fact]
    public async Task Resolve_ListsEveryParameterWithoutAValue()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Resolve("/src",
            args: new() { ["VERSION"] = "{version.value}" },
            secrets: [new BuildSecret("NPM_TOKEN", BuildSecretKind.Env, "env", "{npm-token.value}", null)]));

        ex.Message.ShouldContain("'web': build argument 'VERSION' uses parameter 'version', which has no value");
        ex.Message.ShouldContain("'web': build secret 'NPM_TOKEN' uses parameter 'npm-token', which has no value. " +
                                 "Set the Parameters__npm_token environment variable");
    }

    [Theory]
    [InlineData("{db.connectionString}")]
    [InlineData("{db.bindings.tcp.host}")]
    public async Task Resolve_RefusesWhatOnlyExistsOnceDeployed(string value)
        => (await Should.ThrowAsync<InvalidOperationException>(() => Resolve("/src", args: new() { ["DB"] = value })))
            .Message.ShouldContain($"build argument 'DB' refers to {value}, which only exists once the app is deployed");

    [Fact]
    public async Task Resolve_Warns_WhenABuildArgGetsASecret()
    {
        var logger = new ListLogger();
        await Resolve("/src", args: new() { ["TOKEN"] = "{npm-token.value}" }, parameters: new() { ["npm-token"] = "s3cret" },
            logger: logger);

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("build argument 'TOKEN' gets the value of a secret parameter");
        logger.Warnings.Single().ShouldNotContain("s3cret");
    }

    [Fact]
    public void EnsureBuildable_RefusesAMissingDockerfile()
    {
        using var dir = new TempDir();
        Should.Throw<InvalidOperationException>(() => DockerfileBuildCommands.EnsureBuildable("web",
                new DockerfileBuild(dir.Path, Path.Combine(dir.Path, "Dockerfile"), new System.Collections.Generic.Dictionary<string, string>(), [])))
            .Message.ShouldContain("does not exist");
    }

    // ── Publisher ───────────────────────────────────────────────────────────

    private static (AspireManifest Manifest, TempDir Dir) WebApp(string extra = "")
    {
        var dir = new TempDir();
        Directory.CreateDirectory(Path.Combine(dir.Path, "web"));
        File.WriteAllText(Path.Combine(dir.Path, "web", "Dockerfile"), "FROM scratch\n");
        var manifest = Parse($$"""
            { "resources": { "web": { "type": "dockerfile.v0", "path": "web/Dockerfile", "context": "web",
                                      "buildArgs": { "MODE": "prod" } } {{extra}} } }
            """).WithBuildPathsRelativeTo(dir.Path);
        return (manifest, dir);
    }

    private static Publisher Publisher(FakeProcessRunner runner) => new(NullLogger<Publisher>.Instance)
    {
        Runner = runner,
        Time = new FixedTime(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero))
    };

    [Fact]
    public async Task Publisher_BuildsAndPushesADockerfile_AndRecordsTheDigest()
    {
        var (manifest, dir) = WebApp();
        using var _ = dir;
        var runner = new FakeProcessRunner()
            .When(["push"], new ProcessResult(0, $"v1: digest: {Digest} size: 1234\n", ""));
        var config = new EnvironmentConfig { ContainerRegistry = "reg.example.com/app", ImageTag = "v1" };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        var build = runner.Single("build");
        build.FileName.ShouldBe("docker");
        build.Args.ShouldBe(
        [
            "build", "--platform", "linux/amd64", "-f", Path.Combine(dir.Path, "web", "Dockerfile"),
            "-t", "reg.example.com/app/web:v1", "--build-arg", "MODE=prod", Path.Combine(dir.Path, "web")
        ]);
        runner.Single("push").Args.ShouldBe(["push", "reg.example.com/app/web:v1"]);
        config.PublishedImages.TryGetDigest("reg.example.com/app/web", "v1", out var digest).ShouldBeTrue();
        digest.ShouldBe(Digest);
    }

    [Fact]
    public async Task Publisher_KeepsADockerfileBuildLocal_WithoutARegistry()
    {
        var (manifest, dir) = WebApp();
        using var _ = dir;
        var runner = new FakeProcessRunner();
        var config = new EnvironmentConfig { ImageTag = "v1" };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        runner.Single("build").Args.ShouldContain("web:v1");
        runner.Calls.ShouldNotContain(c => c.Args.Contains("push"));
        config.PublishedImages.HasChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task Publisher_WithPodman_ReadsTheDigestFromTheDigestFile()
    {
        var (manifest, dir) = WebApp();
        using var _ = dir;
        var runner = new FakeProcessRunner().When(spec => spec.Args.Contains("--digestfile"), spec =>
        {
            File.WriteAllText(spec.Args[spec.Args.ToList().IndexOf("--digestfile") + 1], Digest + "\n");
            return new ProcessResult(0, "", "");
        });
        var config = new EnvironmentConfig { ContainerRegistry = "reg", ImageTag = "v1", ContainerRuntime = ContainerRuntime.Podman };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        runner.Single("build").FileName.ShouldBe("podman");
        config.PublishedImages.TryGetDigest("reg/web", "v1", out var digest).ShouldBeTrue();
        digest.ShouldBe(Digest);
    }

    [Fact]
    public async Task Publisher_StopsBeforeBuildingAnything_WhenABuildSecretHasNoValue()
    {
        using var dir = new TempDir();
        var manifest = Parse("""
            { "resources": {
                "api": { "type": "project.v0", "path": "Api/Api.csproj" },
                "go": { "type": "container.v1", "build": { "context": "go", "dockerfile": "go/Dockerfile",
                         "secrets": { "TOKEN": { "type": "env" } } } } } }
            """);
        var runner = new FakeProcessRunner();

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Publisher(runner).PublishAsync(manifest, new EnvironmentConfig(), dir.Path, TestContext.Current.CancellationToken));

        runner.Calls.ShouldBeEmpty();
    }

    private const string NpmToken = """
        , "npm-token": { "type": "parameter.v0", "value": "{npm-token.inputs.value}",
                         "inputs": { "value": { "type": "string", "secret": true } } }
        """;

    private const string Version = """
        , "version": { "type": "parameter.v0", "value": "{version.inputs.value}",
                       "inputs": { "value": { "type": "string" } } }
        """;

    [Fact]
    public async Task Publisher_StopsBeforeBuildingAnything_WhenABuildSecretsParameterHasNoValue()
    {
        var (manifest, dir) = WebApp(NpmToken);
        using var _ = dir;
        manifest.Resources["go"] = Parse("""
            { "resources": { "go": { "type": "container.v1", "build": { "context": "web", "dockerfile": "web/Dockerfile",
                                     "secrets": { "NPM_TOKEN": { "type": "env", "value": "{npm-token.value}" } } } } } }
            """).WithBuildPathsRelativeTo(dir.Path).Resources["go"];
        var runner = new FakeProcessRunner();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() =>
            Publisher(runner).PublishAsync(manifest, new EnvironmentConfig(), dir.Path, TestContext.Current.CancellationToken));

        ex.Message.ShouldContain("'go': build secret 'NPM_TOKEN' uses parameter 'npm-token', which has no value");
        runner.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ContainerRuntime.Docker, "docker", "1")]
    [InlineData(ContainerRuntime.Podman, "podman", null)]
    public async Task Publisher_PassesBuildSecrets_ThroughTheEnvironment(ContainerRuntime runtime, string tool, string? buildKit)
    {
        var (manifest, dir) = WebApp(NpmToken + Version);
        using var _ = dir;
        manifest.Resources["go"] = Parse("""
            { "resources": { "go": { "type": "container.v1", "build": { "context": "web", "dockerfile": "web/Dockerfile",
                                     "args": { "VERSION": "{version.value}" },
                                     "secrets": { "NPM_TOKEN": { "type": "env", "value": "{npm-token.value}" } } } } } }
            """).WithBuildPathsRelativeTo(dir.Path).Resources["go"];
        var runner = new FakeProcessRunner();
        var config = new EnvironmentConfig
        {
            ImageTag = "v1", ContainerRuntime = runtime,
            Parameters = new(StringComparer.OrdinalIgnoreCase) { ["npm-token"] = "s3cret", ["version"] = "1.2" }
        };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        var build = runner.Calls.Single(c => c.FileName == tool && c.Args.Contains("go:v1"));
        build.Args.ShouldContain("VERSION=1.2");
        build.Args.ShouldContain("id=NPM_TOKEN,env=DEPLOYIFY_BUILD_SECRET_0");
        build.Args.ShouldNotContain(a => a.Contains("s3cret"));
        build.Env.ShouldNotBeNull();
        build.Env["DEPLOYIFY_BUILD_SECRET_0"].ShouldBe("s3cret");
        (build.Env.TryGetValue("DOCKER_BUILDKIT", out var kit) ? kit : null).ShouldBe(buildKit);

        // A build without secrets runs as before.
        runner.Calls.Single(c => c.FileName == tool && c.Args.Contains("web:v1")).Env.ShouldBeNull();
    }

    [Fact]
    public async Task Publisher_RecordsAProjectsDigest_FromDotnetPublish()
    {
        using var dir = new TempDir();
        var manifest = Parse("""{ "resources": { "api": { "type": "project.v0", "path": "Api/Api.csproj" } } }""");
        var runner = new FakeProcessRunner().When(["-t:PublishContainer"], new ProcessResult(0,
            $$"""{ "Properties": { "GeneratedContainerDigest": "{{Digest}}", "GeneratedContainerNames": "" } }""", ""));
        var config = new EnvironmentConfig { ContainerRegistry = "reg.example.com/app", ImageTag = "v1" };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        var publish = runner.Single("-t:PublishContainer");
        publish.Args.ShouldContain("-getProperty:GeneratedContainerDigest");
        publish.Args.ShouldContain("-getProperty:GeneratedContainerNames");
        config.PublishedImages.TryGetDigest("reg.example.com/app/api", "v1", out var digest).ShouldBeTrue();
        digest.ShouldBe(Digest);
    }

    [Fact]
    public async Task Publisher_RecordsNoDigest_ForALocalProjectImage()
    {
        using var dir = new TempDir();
        var manifest = Parse("""{ "resources": { "api": { "type": "project.v0", "path": "Api/Api.csproj" } } }""");
        var runner = new FakeProcessRunner().When(["-t:PublishContainer"], new ProcessResult(0,
            $$"""{ "Properties": { "GeneratedContainerDigest": "{{Digest}}" } }""", ""));
        var config = new EnvironmentConfig { ImageTag = "v1" };

        await Publisher(runner).PublishAsync(manifest, config, dir.Path, TestContext.Current.CancellationToken);

        config.PublishedImages.HasChanges.ShouldBeFalse();
    }

    [Theory]
    [InlineData("v1: digest: " + Digest + " size: 1234", Digest)]
    [InlineData("The push refers to repository [reg/web]\nabc: Pushed\nv1: digest: " + Digest + " size: 9", Digest)]
    [InlineData("pushed, no digest here", null)]
    public void ReadPushDigest(string output, string? expected)
        => Deployify.Core.Services.Publisher.ReadPushDigest(output).ShouldBe(expected);

    [Theory]
    [InlineData("""{ "Properties": { "GeneratedContainerDigest": "" } }""", null)]
    [InlineData("error MSB4018: boom\n{ \"Properties\": { \"GeneratedContainerDigest\": \"" + Digest + "\" } }", Digest)]
    public void ReadSdkDigest(string output, string? expected)
        => Deployify.Core.Services.Publisher.ReadSdkDigest(output).ShouldBe(expected);

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public System.Collections.Generic.List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class DockerfileBuildComparer : System.Collections.Generic.IEqualityComparer<DockerfileBuild?>
    {
        public bool Equals(DockerfileBuild? x, DockerfileBuild? y)
            => x is not null && y is not null && x.Context == y.Context && x.Dockerfile == y.Dockerfile &&
               x.Args.OrderBy(a => a.Key).SequenceEqual(y.Args.OrderBy(a => a.Key)) && x.Secrets.SequenceEqual(y.Secrets);

        public int GetHashCode(DockerfileBuild? obj) => 0;
    }
}
