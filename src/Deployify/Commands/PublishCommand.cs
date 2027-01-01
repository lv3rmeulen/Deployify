using System;
using System.CommandLine;
using Deployify.Core.Models;
using Spectre.Console;

namespace Deployify.Commands;

public static class PublishCommand
{
    public static Command Build()
    {
        var imageTagOpt = new Option<string?>("--image-tag", "-i")
        {
            Description = "Override image tag for this publish run."
        };
        var runtimeOpt = new Option<ContainerRuntime?>("--container-runtime")
        {
            Description = "Override container runtime for this run: docker | podman."
        };

        var cmd = new Command("publish", "Build and push service images or artifacts.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(GlobalOptions.DryRun);
        cmd.Options.Add(imageTagOpt);
        cmd.Options.Add(runtimeOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var projectPath = parseResult.GetValue(GlobalOptions.ProjectPath)!;
            var envOverride = parseResult.GetValue(GlobalOptions.Environment);
            var targetOverride = parseResult.GetValue(GlobalOptions.Target);
            var dryRun = parseResult.GetValue(GlobalOptions.DryRun);
            var tagOverride = parseResult.GetValue(imageTagOpt);
            var runtimeOverride = parseResult.GetValue(runtimeOpt);

            ResolvedContext resolved;
            try
            {
                resolved = await DependencyInjection.ResolveAsync(projectPath, envOverride, targetOverride, ct,
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            var (_, config, envName, _, target, directory) = resolved;

            if (tagOverride is not null)
            {
                config.ImageTag = tagOverride;
            }

            if (runtimeOverride is not null)
            {
                config.ContainerRuntime = runtimeOverride.Value;
            }

            AnsiConsole.MarkupLineInterpolated(
                $"[dim]Environment: [cyan]{envName}[/] Target: [cyan]{target.DisplayName}[/] Runtime: [cyan]{config.ContainerRuntime}[/][/]\n");

            var manifest = await resolved.LoadManifestAsync(ct);
            if (manifest is null)
            {
                return 1;
            }

            if (dryRun)
            {
                AnsiConsole.MarkupLine("[yellow]Dry-run: would publish the following services:[/]");
                foreach (var (name, res) in manifest.Resources)
                {
                    if (res.IsBuiltImage)
                    {
                        AnsiConsole.MarkupLineInterpolated($"  [cyan]{name}[/] [dim]({(res.IsProject ? "project" : "Dockerfile")})[/]");
                    }
                }

                if (config.Sbom.Enabled)
                {
                    var format = config.Sbom.Format == SbomFormat.CycloneDx ? "CycloneDX" : "SPDX";
                    var attest = !config.Sbom.Attest || string.IsNullOrEmpty(config.ContainerRegistry)
                        ? "not attested"
                        : $"attested with cosign ({(string.IsNullOrWhiteSpace(config.Sbom.Key) ? "keyless" : "key")})";
                    AnsiConsole.MarkupLineInterpolated($"[dim]SBOM: {format}, {attest}.[/]");
                }

                if (config.Signing.Enabled)
                {
                    var signing = string.IsNullOrEmpty(config.ContainerRegistry)
                        ? "not signed, the images stay local"
                        : $"cosign, by digest ({(string.IsNullOrWhiteSpace(config.Signing.Key) ? "keyless" : "key")})";
                    AnsiConsole.MarkupLineInterpolated($"[dim]Signing: {signing}.[/]");
                }

                return 0;
            }

            try
            {
                await ConsoleStatus.RunAsync("Publishing...",
                    () => target.PublishAsync(manifest, config, resolved.AppHostDirectory, ct));
            }
            catch (InvalidOperationException ex)
            {
                // What is missing or went wrong, in words: no Docker, no registry, a failed build.
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            await resolved.RecordPublishedImagesAsync(manifest, ct);

            foreach (var (reference, image) in config.PublishedImages.Recorded)
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]  {reference} → {image.Digest}[/]");
            }

            AnsiConsole.MarkupLine("[green]Publish complete.[/]");

            return 0;
        });

        return cmd;
    }
}
