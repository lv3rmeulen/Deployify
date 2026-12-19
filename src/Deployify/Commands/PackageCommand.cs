using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.Services;
using Deployify.Target.Nomad;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>
/// Publishes each project service for Linux, zips the output with a launcher
/// (<see cref="RawExecPackage"/>) and uploads the zip to the configured artifact store. The
/// artifact's URL and checksum are written back to <c>deployify-state.json</c> so the next
/// <c>generate</c>/<c>plan</c> adds the artifact that downloads it to the Nomad job.
///
/// Only applicable when the active environment targets Nomad with
/// <c>deploymentMode: RawExec</c> and an <c>artifactStore</c> is configured.
/// </summary>
public static class PackageCommand
{
    /// <summary>The runtime projects are published for when <c>--runtime</c> isn't given.</summary>
    public const string DefaultRuntime = "linux-x64";

    public static Command Build()
    {
        var publishDirOpt = new Option<string?>("--publish-dir")
        {
            Description = "Use output you already published instead of publishing each project: the folder itself, " +
                "or with several projects a folder holding one subfolder per service."
        };

        var runtimeOpt = new Option<string?>("--runtime", "-r")
        {
            Description = $"Runtime the projects are published for, self-contained (default: {DefaultRuntime})."
        };

        var cmd = new Command("package",
            "Publish each project for Linux, zip it and upload it to the artifact store (raw_exec Nomad deployments only).");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(GlobalOptions.DryRun);
        cmd.Options.Add(publishDirOpt);
        cmd.Options.Add(runtimeOpt);
        var imageTagOpt = new Option<string?>("--image-tag", "-i")
        {
            Description = "Version used in the artifact file names (defaults to the environment's image tag)."
        };
        cmd.Options.Add(imageTagOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var projectPath = parseResult.GetValue(GlobalOptions.ProjectPath)!;
            var envOverride = parseResult.GetValue(GlobalOptions.Environment);
            var targetOpt = parseResult.GetValue(GlobalOptions.Target);
            var dryRun = parseResult.GetValue(GlobalOptions.DryRun);
            var publishDir = parseResult.GetValue(publishDirOpt);
            var runtime = parseResult.GetValue(runtimeOpt) ?? DefaultRuntime;
            var tagOverride = parseResult.GetValue(imageTagOpt);

            ResolvedContext resolved;
            try
            {
                resolved = await DependencyInjection.ResolveAsync(projectPath, envOverride, targetOpt, ct,
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            var (_, config, envName, targetType, _, directory) = resolved;
            // Only names the files; the environment's own image tag stays as it is.
            var tag = string.IsNullOrWhiteSpace(tagOverride) ? config.ImageTag : tagOverride.Trim();

            if (targetType != DeploymentTargetType.Nomad)
            {
                AnsiConsole.MarkupLine("[yellow]! package is only applicable to Nomad targets.[/]");
                return 0;
            }

            // Read Nomad target config
            NomadTargetConfig? nomadCfg = null;
            if (config.TargetConfig.TryGetValue("nomad", out var raw) && raw is JsonElement el)
            {
                nomadCfg = el.Deserialize<NomadTargetConfig>(TargetConfigJsonOptions.Default);
            }

            nomadCfg ??= new NomadTargetConfig();

            if (nomadCfg.DeploymentMode != NomadDeploymentMode.RawExec)
            {
                AnsiConsole.MarkupLine("[yellow]! package is only applicable when deploymentMode is RawExec.[/]");
                return 0;
            }

            if (nomadCfg.ArtifactStore is null)
            {
                AnsiConsole.MarkupLine("[red]✗[/] No artifactStore configured in targetConfig.nomad. " +
                    "Add an artifactStore section to deployify-state.json.");
                return 1;
            }

            var manifest = await resolved.LoadManifestAsync(ct);
            if (manifest is null)
            {
                return 1;
            }

            AnsiConsole.MarkupLineInterpolated(
                $"[dim]Environment: [cyan]{envName}[/] Target: [cyan]Nomad (RawExec)[/] Store: [cyan]{nomadCfg.ArtifactStore.Type}[/][/]\n");

            var logger = resolved.Services.GetRequiredService<ILogger<PackageLog>>();
            var store = ArtifactStoreFactory.Create(nomadCfg.ArtifactStore, logger, config.StateDirectory);

            var projects = new List<(string Name, string ProjectFile)>();
            foreach (var (name, resource) in manifest.Resources)
            {
                if (resource.IsProject && resource.Path is not null)
                {
                    projects.Add((name, ResolveProjectPath(resolved.AppHostDirectory, resource.Path)));
                }
            }

            var uploaded = new Dictionary<string, (string Url, string Checksum)>();
            var work = Path.Combine(Path.GetTempPath(), $"deployify-package-{Guid.NewGuid():N}");

            try
            {
                foreach (var (name, projectFile) in projects)
                {
                    AnsiConsole.MarkupInterpolated($"[bold]Packaging[/] [cyan]{name}[/]... ");

                    string sourceDir;
                    if (publishDir is not null)
                    {
                        var root = Path.GetFullPath(publishDir);
                        sourceDir = Directory.Exists(Path.Combine(root, name)) ? Path.Combine(root, name) : root;
                        if (!Directory.Exists(sourceDir))
                        {
                            AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {sourceDir} doesn't exist.");
                            return 1;
                        }

                        if (sourceDir == root && projects.Count > 1)
                        {
                            AnsiConsole.MarkupLineInterpolated(
                                $"[red]✗[/] {root} has no [cyan]{name}[/] folder; with several projects, --publish-dir needs one per service.");
                            return 1;
                        }
                    }
                    else if (dryRun)
                    {
                        AnsiConsole.MarkupLineInterpolated($"[dim](dry-run) would publish {projectFile} for {runtime} and upload it[/]");
                        continue;
                    }
                    else
                    {
                        sourceDir = Path.Combine(work, "publish", name);
                        AnsiConsole.MarkupInterpolated($"[dim]publishing for {runtime}[/] ");
                        (await ProcessRunner.Default.RunAsync(new ProcessSpec("dotnet",
                        [
                            "publish", projectFile, "-c", "Release", "-r", runtime, "--self-contained", "true",
                            "-o", sourceDir, "--nologo"
                        ]) { Log = logger }, ct)).EnsureSuccess($"dotnet publish {Path.GetFileName(projectFile)}");
                    }

                    if (dryRun)
                    {
                        AnsiConsole.MarkupLineInterpolated($"[dim](dry-run) would zip {sourceDir} and upload it[/]");
                        continue;
                    }

                    Directory.CreateDirectory(work);
                    var zipPath = Path.Combine(work, $"{name}.zip");
                    var (app, checksum) = await RawExecPackage.CreateAsync(
                        sourceDir, zipPath, Path.GetFileNameWithoutExtension(projectFile), ct);
                    var sizeMb = new FileInfo(zipPath).Length / 1024.0 / 1024.0;
                    AnsiConsole.MarkupInterpolated($"[dim]{app}, {sizeMb:F1} MB[/] → uploading... ");

                    // The content's hash is in the name, so a build never replaces another one's zip:
                    // the job changes whenever the content does, and a rollback finds the old zip.
                    var version = $"{tag}-{checksum["sha256:".Length..][..12]}";
                    var url = await store.UploadAsync(name, version, zipPath, ct);
                    uploaded[name] = (url, checksum);

                    AnsiConsole.MarkupLine("[green]✓[/]");
                    // An Azure download link carries a SAS, which isn't for the console.
                    AnsiConsole.MarkupLineInterpolated($"  [dim]{url.Split('?')[0]}[/]");
                }

                if (!dryRun && uploaded.Count > 0)
                {
                    // Write artifact URLs back into state so generate/plan picks them up
                    await WriteArtifactsToStateAsync(directory, envName, uploaded, config, ct);
                    AnsiConsole.MarkupLine("\n[green]✓[/] Artifact URLs saved to deployify-state.json.");
                    AnsiConsole.MarkupLine("[dim]Run [cyan]deployify generate[/] or [cyan]deployify plan[/] to update the job files.[/]");
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(work))
                    {
                        Directory.Delete(work, recursive: true);
                    }
                }
                catch
                {
                    /* ignore */
                }
            }

            return 0;
        });

        return cmd;
    }

    private static string ResolveProjectPath(string appHostDirectory, string resourcePath)
    {
        var normalized = resourcePath.Replace('/', Path.DirectorySeparatorChar)
                                     .Replace('\\', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(appHostDirectory, normalized));
    }

    /// <summary>
    /// Writes the uploaded artifacts into the state file so the job generator picks them up on the
    /// next generate/plan, as <c>serviceOverrides[name].artifactUrl</c> and <c>artifactChecksum</c>.
    /// </summary>
    private static async Task WriteArtifactsToStateAsync(
        string directory,
        string envName,
        Dictionary<string, (string Url, string Checksum)> uploaded,
        EnvironmentConfig config,
        CancellationToken ct)
    {
        foreach (var (name, (url, checksum)) in uploaded)
        {
            if (!config.ServiceOverrides.TryGetValue(name, out var ov))
            {
                ov = new ServiceOverride();
                config.ServiceOverrides[name] = ov;
            }

            ov.ArtifactUrl = url;
            ov.ArtifactChecksum = checksum;
        }

        // Go through the StateManager so the file keeps its format and every other
        // environment is preserved.
        var stateManager = new StateManager();
        var stateFile = await stateManager.LoadFileAsync(directory, ct);
        stateFile.Environments[envName] = config;
        await stateManager.SaveFileAsync(stateFile, directory, ct);
    }

    /// <summary>Log category for this command (a static class can't be a type argument).</summary>
    private sealed class PackageLog;
}
