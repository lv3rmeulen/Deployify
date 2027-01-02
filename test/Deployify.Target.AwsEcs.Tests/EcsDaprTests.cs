using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>The Dapr sidecar: its component files, and a warning for the latest image.</summary>
public sealed class EcsDaprTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AspireManifest Manifest() => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new()
            {
                Type = "project.v0", Path = "Api/Api.csproj",
                Annotations = new Dictionary<string, string> { ["dapr/enabled"] = "true" },
                Bindings = new Dictionary<string, AspireBinding> { ["http"] = new() { ContainerPort = 8080, Scheme = "http", Protocol = "tcp" } }
            }
        }
    };

    private static async Task<JsonElement> TaskDefinitionAsync(EnvironmentConfig config, WarningLoggers? loggers = null)
    {
        using var dir = new EcsFixtures.TempDir();
        var generator = new EcsTaskDefinitionGenerator(loggers?.CreateLogger("ecs"));
        var cfg = new EcsTargetConfig();
        var svc = (await generator.GenerateAsync(Manifest(), config, cfg, Ct)).Single();
        var path = await generator.WriteTaskDefinitionAsync(svc, config, cfg, dir.Path, Ct);
        return JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct)).RootElement.Clone();
    }

    private static EnvironmentConfig WithComponents(EcsFixtures.TempDir state)
    {
        Directory.CreateDirectory(Path.Combine(state.Path, "components"));
        File.WriteAllText(Path.Combine(state.Path, "components", "statestore.yaml"), "apiVersion: dapr.io/v1alpha1\r\nkind: Component\r\nmetadata:\r\n  name: 'it''s'\r\n");
        File.WriteAllText(Path.Combine(state.Path, "components", "readme.md"), "not a component");
        var config = EcsFixtures.EcsConfig();
        config.StateDirectory = state.Path;
        config.Dapr.ComponentsPath = "components";
        config.Dapr.DaprVersion = "1.15.4";
        return config;
    }

    private static JsonElement Container(JsonElement taskDef, string name)
        => taskDef.GetProperty("containerDefinitions").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    [Fact]
    public async Task ComponentFiles_AreWrittenToAVolume_TheSidecarReadsThemFrom()
    {
        using var state = new EcsFixtures.TempDir();

        var taskDef = await TaskDefinitionAsync(WithComponents(state));

        taskDef.GetProperty("volumes")[0].GetProperty("name").GetString().ShouldBe("dapr-components");
        var writer = Container(taskDef, "api-dapr-components");
        writer.GetProperty("essential").GetBoolean().ShouldBeFalse();
        writer.GetProperty("mountPoints")[0].GetProperty("containerPath").GetString().ShouldBe("/dapr-components");
        var sidecar = Container(taskDef, "api-dapr");
        var command = sidecar.GetProperty("command").EnumerateArray().Select(a => a.GetString()).ToList();
        command[command.IndexOf("--resources-path") + 1].ShouldBe("/dapr-components");
        sidecar.GetProperty("mountPoints")[0].GetProperty("readOnly").GetBoolean().ShouldBeTrue();
        sidecar.GetProperty("dependsOn").EnumerateArray()
            .ShouldContain(d => d.GetProperty("containerName").GetString() == "api-dapr-components" && d.GetProperty("condition").GetString() == "SUCCESS");
        sidecar.GetProperty("image").GetString().ShouldBe("daprio/daprd:1.15.4");
    }

    [Fact]
    public async Task TheWritersScript_WritesTheFilesAsTheyAre_WithLfLineEndings()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // needs sh and base64
        }

        using var state = new EcsFixtures.TempDir();
        using var output = new EcsFixtures.TempDir();
        var taskDef = await TaskDefinitionAsync(WithComponents(state));
        var script = Container(taskDef, "api-dapr-components").GetProperty("command")[0].GetString()!
            .Replace("/dapr-components/", output.Path + "/", StringComparison.Ordinal);

        using var sh = Process.Start(new ProcessStartInfo("sh", ["-c", script]))!;
        await sh.WaitForExitAsync(Ct);

        sh.ExitCode.ShouldBe(0);
        Directory.GetFiles(output.Path).Select(Path.GetFileName).ShouldBe(["statestore.yaml"]);
        (await File.ReadAllTextAsync(Path.Combine(output.Path, "statestore.yaml"), Ct))
            .ShouldBe("apiVersion: dapr.io/v1alpha1\nkind: Component\nmetadata:\n  name: 'it''s'\n");
    }

    [Fact]
    public async Task AComponentsFolderThatDoesNotExist_StopsTheRun()
    {
        var config = EcsFixtures.EcsConfig();
        config.Dapr.ComponentsPath = "/no/such/folder";

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => TaskDefinitionAsync(config));

        ex.Message.ShouldContain("The Dapr components folder '/no/such/folder'");
    }

    [Fact]
    public async Task WithoutComponents_ThereIsNoWriterOrVolume()
    {
        var taskDef = await TaskDefinitionAsync(EcsFixtures.EcsConfig());

        taskDef.TryGetProperty("volumes", out _).ShouldBeFalse();
        taskDef.GetProperty("containerDefinitions").GetArrayLength().ShouldBe(2);
    }

    [Fact]
    public async Task TheLatestImage_GetsAWarning()
    {
        var loggers = new WarningLoggers();

        await TaskDefinitionAsync(EcsFixtures.EcsConfig(), loggers);

        loggers.Warnings.ShouldContain(w => w.StartsWith("The Dapr sidecar runs daprio/daprd:latest"));
    }
}
