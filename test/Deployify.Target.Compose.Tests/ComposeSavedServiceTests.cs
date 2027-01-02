using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Compose.Tests;

/// <summary>A rollback brings a service back whole, not only its image and environment (#77).</summary>
public sealed class ComposeSavedServiceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Image = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string OldHash = "aaaaaaaaaaaaaaaaaaaaaaaa";
    private const string NewHash = "bbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly TempDir _dir = new();
    private readonly FakeProcessRunner _fake = new();
    private readonly ComposeDeploymentTarget _target;

    public ComposeSavedServiceTests()
    {
        File.WriteAllText(ComposeFile, "services: {}");
        _target = new(Substitute.For<IPublisher>(), NullLogger<ComposeDeploymentTarget>.Instance) { Processes = _fake };
        _fake.When(["ps", "-a", "-q"], new(0, "c1\n", ""));
        _fake.When(s => s.Args.Contains("label=com.docker.compose.service=api-dapr"), _ => new(0, "", ""));
    }

    public void Dispose() => _dir.Dispose();

    private string ComposeFile => Path.Combine(_dir.Path, "compose.yml");
    private string Saved(string hash) => Path.Combine(_dir.Path, ".deployify-rollback", $"api.{hash[..12]}.yml");

    /// <summary>The container that runs, and what Compose makes of the compose files.</summary>
    private void Runs(string hash, string argument, string? configFiles = null, bool sidecar = false)
    {
        _fake.When(["inspect", "c1"], new(0, new JsonArray(new JsonObject
        {
            ["Id"] = "c1", ["Image"] = Image, ["State"] = new JsonObject { ["Status"] = "running" },
            ["Config"] = new JsonObject
            {
                ["Env"] = new JsonArray("MODE=same"),
                ["Labels"] = new JsonObject
                {
                    ["com.docker.compose.project.config_files"] = configFiles ?? ComposeFile, ["com.docker.compose.config-hash"] = hash
                }
            }
        }).ToJsonString(), ""));
        _fake.When(["config", "--format", "json"], new(0, Project(argument, sidecar), ""));
    }

    private static string Project(string argument, bool sidecar = false)
    {
        var project = JsonNode.Parse("""
            {
              "name": "testproject",
              "services": {
                "api": { "image": "api:1", "depends_on": { "db": { "condition": "service_started" } }, "configs": [ { "source": "api-conf", "target": "/x" } ] },
                "db": { "image": "db:1", "environment": { "PASSWORD": "dbsecret" }, "configs": [ { "source": "db-conf", "target": "/y" } ] }
              },
              "networks": { "testproject": { "name": "testproject", "external": true } },
              "volumes": { "data": { "name": "testproject_data" } },
              "configs": { "api-conf": { "content": "price $$5 é" }, "db-conf": { "content": "dbsecret" } }
            }
            """)!;
        project["services"]!["api"]!["command"] = new JsonArray(argument);
        if (sidecar)
        {
            project["services"]!["api-dapr"] = new JsonObject { ["image"] = "daprd", ["network_mode"] = "service:api", ["depends_on"] = new JsonObject() };
        }

        return project.ToJsonString();
    }

    private Task<AppliedRevision> ApplyAsync()
        => _target.ApplyServiceAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), _dir.Path, "api", Ct);

    private Task<ServiceSnapshot> CaptureAsync()
        => _target.CaptureAsync(Fixtures.SingleService("api"), Fixtures.ComposeConfig(), "api", Ct);

    private ProcessSpec[] Ups() => [.. _fake.Calls.Where(c => c.Args.Contains("up"))];

    [Fact]
    public async Task ARollback_UsesTheServiceAsItWasDeployed_NotTheNewComposeFile()
    {
        Runs(OldHash, "old");
        await ApplyAsync();
        var snapshot = await CaptureAsync();
        Runs(NewHash, "new");
        await ApplyAsync();
        _fake.Calls.Clear();

        (await _target.RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct)).ShouldBe(Image);

        var args = Ups().ShouldHaveSingleItem().Args.ToList();
        args[args.IndexOf("-f") + 1].ShouldBe(Saved(OldHash));
        args[args.LastIndexOf("-f") + 1].ShouldBe(Path.Combine(_dir.Path, "rollback.api.override.yml"));
        args.ShouldNotContain(ComposeFile);
        (await File.ReadAllTextAsync(Saved(OldHash), Ct)).ShouldContain("\"old\"");
        (await File.ReadAllTextAsync(args[args.LastIndexOf("-f") + 1], Ct)).ShouldNotContain("environment");
    }

    /// <summary>Image and environment are the same: only the configuration hash tells the two versions apart.</summary>
    [Fact]
    public async Task ARollback_ToWhatStillRuns_DoesNothing()
    {
        Runs(OldHash, "old");
        await ApplyAsync();
        var snapshot = await CaptureAsync();
        _fake.Calls.Clear();

        await _target.RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct);

        Ups().ShouldBeEmpty();
    }

    /// <summary>Its label names the saved file, in the folder below: the next rollout saves and restores it in the same places.</summary>
    [Fact]
    public async Task AServiceARollbackBroughtBack_CanBeBroughtBackAgain()
    {
        Runs(OldHash, "old");
        await ApplyAsync();
        var snapshot = await CaptureAsync();
        const string restoredHash = "cccccccccccccccccccccccc";
        var overrideFile = Path.Combine(_dir.Path, "rollback.api.override.yml");
        Runs(restoredHash, "old", $"{Saved(OldHash)},{overrideFile}");
        await _target.RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct);

        var again = await CaptureAsync();
        Runs(NewHash, "new");
        _fake.Calls.Clear();
        await _target.RestoreAsync(Fixtures.ComposeConfig(), again, Ct);

        Ups().ShouldHaveSingleItem().Args.ShouldContain(Saved(restoredHash));
        Directory.Exists(Path.Combine(_dir.Path, ".deployify-rollback", ".deployify-rollback")).ShouldBeFalse();
    }

    /// <summary>A service deployed by an earlier Deployify has nothing saved: its image and environment come back, as before.</summary>
    [Fact]
    public async Task WithoutASavedService_TheEnvironmentIsSaved()
    {
        Runs(OldHash, "old");

        var snapshot = await CaptureAsync();

        snapshot.Data.ShouldNotContainKey("savedService");
        File.Exists(snapshot.Data["envBackup"]).ShouldBeTrue();
    }

    [Fact]
    public async Task ASidecarTheOldVersionDidntHave_IsRemoved()
    {
        Runs(OldHash, "old");
        await ApplyAsync();
        var snapshot = await CaptureAsync();
        Runs(NewHash, "new", sidecar: true);
        _fake.When(s => s.Args.Contains("label=com.docker.compose.service=api-dapr"), _ => new(0, "c2\n", ""));
        _fake.When(["inspect", "c2"], new(0, """[{"Id":"c2","Image":"daprd","State":{"Status":"running"}}]""", ""));

        await _target.RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct);

        _fake.Single("rm", "-f").Args.ShouldContain("c2");
        _fake.Calls.ShouldNotContain(c => c.Args.Contains("--force-recreate"));
    }

    [Fact]
    public async Task ASidecarTheOldVersionHad_ComesBack()
    {
        Runs(OldHash, "old", sidecar: true);
        await ApplyAsync();
        var snapshot = await CaptureAsync();
        Runs(NewHash, "new");

        await _target.RestoreAsync(Fixtures.ComposeConfig(), snapshot, Ct);

        _fake.Single("--force-recreate", "api-dapr").Args.ShouldContain(Saved(OldHash));
    }

    /// <summary>A deployment that worked doesn't fail because it couldn't be saved.</summary>
    [Fact]
    public async Task AServiceThatCantBeSaved_IsStillDeployed()
    {
        Runs(OldHash, "old");
        _fake.When(["config", "--format", "json"], new(1, "", "unknown flag"));

        (await ApplyAsync()).Success.ShouldBeTrue();

        File.Exists(Saved(OldHash)).ShouldBeFalse();
    }

    [Fact]
    public async Task TheSavedFile_IsSecret_AndTheNewestFewAreKept()
    {
        for (var i = 0; i < 7; i++)
        {
            Runs($"{i}{OldHash}", "old");
            await ApplyAsync();
            File.SetLastWriteTimeUtc(Saved($"{i}{OldHash}"), DateTime.UtcNow.AddMinutes(i - 10));
        }

        var files = Directory.GetFiles(Path.GetDirectoryName(Saved(OldHash))!);
        files.Length.ShouldBe(ComposeSavedService.Kept);
        files.ShouldContain(Saved($"6{OldHash}"));
        _fake.Calls.Where(c => c.Args.Contains("config")).ShouldAllBe(c => c.Sensitive);
        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in files)
            {
                File.GetUnixFileMode(file).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Fact]
    public void TheSavedFile_HasOnlyTheServiceAndWhatItUses()
    {
        var text = ComposeSavedService.Extract(Project("old", sidecar: true), "api", "api-dapr")!;

        var saved = JsonNode.Parse(text)!;
        saved["services"]!.AsObject().Select(s => s.Key).ShouldBe(["api", "api-dapr"]);
        saved["services"]!["api"]!["depends_on"].ShouldBeNull();
        saved["configs"]!.AsObject().Select(c => c.Key).ShouldBe(["api-conf"]);
        saved["networks"]!["testproject"]!["external"]!.GetValue<bool>().ShouldBeTrue();
        saved["volumes"]!["data"]!["name"]!.GetValue<string>().ShouldBe("testproject_data");
        text.ShouldContain("price $$5 é"); // as Compose escaped it
        text.ShouldNotContain("dbsecret"); // another service's
        ComposeSavedService.Extract(Project("old"), "gone", "gone-dapr").ShouldBeNull();
    }
}
