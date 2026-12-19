using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// The raw_exec job's command, run the way Nomad runs it: from the task folder, with the package
/// unpacked where the job's artifact block puts it. Proves the command, the artifact's destination
/// and the launcher in the package agree, which no file check on its own does.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RawExecCommandTests
{
    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheJobsCommand_StartsThePackagedExecutable_WithTheAppsArgs_EvenWithoutItsExecutableBit()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "raw_exec jobs run the launcher with /bin/sh on Linux and macOS nodes.");
        using var dir = new TempDir();

        var output = await RunAsync(dir.Path, publish =>
        {
            File.WriteAllText(Path.Combine(publish, "Api.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(publish, "Api"), "#!/bin/sh\necho \"api $*\"\n");
        }, unpacked =>
        {
            // A zip made on Windows, or unpacked by a getter that ignores modes, loses the bit.
            File.SetUnixFileMode(Path.Combine(unpacked, "Api"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        });

        output.ShouldBe("api --port 8080");
    }

    [Fact]
    public async Task TheJobsCommand_RunsAFrameworkDependentApp_WithDotnet()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "raw_exec jobs run the launcher with /bin/sh on Linux and macOS nodes.");
        using var dir = new TempDir();

        // A stand-in for the .NET runtime on the node, which says how it was called.
        var bin = Directory.CreateDirectory(Path.Combine(dir.Path, "bin")).FullName;
        var dotnet = Path.Combine(bin, "dotnet");
        File.WriteAllText(dotnet, "#!/bin/sh\necho \"dotnet $*\"\n");
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var output = await RunAsync(dir.Path, publish =>
        {
            File.WriteAllText(Path.Combine(publish, "Api.runtimeconfig.json"), "{}");
            File.WriteAllText(Path.Combine(publish, "Api.dll"), "not really an assembly");
        }, path: bin);

        output.ShouldBe("dotnet local/Api.dll --port 8080");
    }

    /// <summary>
    /// Generates the raw_exec job for a service with args, packages a publish folder, unpacks the
    /// package where the job's artifact block says, and runs the job's command from the task folder.
    /// Returns what the app printed.
    /// </summary>
    private static async Task<string> RunAsync(
        string root, Action<string> publishOutput, Action<string>? afterUnpack = null, string? path = null)
    {
        var publish = Directory.CreateDirectory(Path.Combine(root, "publish")).FullName;
        publishOutput(publish);
        var zip = Path.Combine(root, "api.zip");
        var (_, checksum) = await RawExecPackage.CreateAsync(publish, zip, "Api", Ct);

        var manifest = Fixtures.SingleService("api");
        manifest.Resources["api"].ExtensionData = new Dictionary<string, JsonElement>
        {
            ["args"] = JsonSerializer.SerializeToElement(new[] { "--port", "8080" })
        };
        var config = Fixtures.NomadConfigWithMode(NomadDeploymentMode.RawExec);
        config.ServiceOverrides["api"] = new ServiceOverride { ArtifactUrl = "https://artifacts.example.com/api.zip", ArtifactChecksum = checksum };
        var generator = new JobGenerator(NullLogger<JobGenerator>.Instance);
        var job = (await generator.GenerateAsync(manifest, config, Ct)).Single();
        var task = (await NomadJobJson.ReadAsync(await generator.WriteJobAsync(job, config, root, Ct))).Task();

        // Nomad's getter unpacks the zip into the artifact's destination, inside the task folder.
        var artifact = task["Artifacts"]!.AsArray().Single()!;
        ((string?)artifact["GetterOptions"]!["archive"]).ShouldBe("zip");
        ((string?)artifact["GetterOptions"]!["checksum"]).ShouldBe(checksum);
        var taskDir = Directory.CreateDirectory(Path.Combine(root, "alloc", "api")).FullName;
        var unpacked = Path.Combine(taskDir, (string)artifact["RelativeDest"]!);
        ZipFile.ExtractToDirectory(zip, unpacked);
        afterUnpack?.Invoke(unpacked);

        // raw_exec runs the command from the task folder.
        var start = new ProcessStartInfo((string)task["Config"]!["command"]!)
        {
            WorkingDirectory = taskDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in NomadJobJson.Strings(task["Config"]!["args"]))
        {
            start.ArgumentList.Add(arg);
        }

        if (path is not null)
        {
            start.Environment["PATH"] = path + ":" + Environment.GetEnvironmentVariable("PATH");
        }

        using var process = Process.Start(start)!;
        var stdout = await process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = await process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct);
        process.ExitCode.ShouldBe(0, stderr);
        return stdout.Trim();
    }
}
