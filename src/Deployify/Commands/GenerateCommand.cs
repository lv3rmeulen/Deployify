using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Spectre.Console;

namespace Deployify.Commands;

public static class GenerateCommand
{
    private static readonly Option<bool> s_portable = new("--portable")
    {
        Description = "Write files that run without Deployify, to a folder of their own (<outputPath>-portable). Secrets are left out, for whoever " +
                      "runs them to fill in, so they don't need a value here. Docker Compose only."
    };

    public static Command Build()
    {
        var cmd = new Command("generate",
            "Generate deployment artifacts (Nomad jobs, manifests, compose files) without contacting the cluster.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(s_portable);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var projectPath = parseResult.GetValue(GlobalOptions.ProjectPath)!;
            var envOverride = parseResult.GetValue(GlobalOptions.Environment);
            var targetOpt = parseResult.GetValue(GlobalOptions.Target);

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

            var (_, config, envName, _, target, directory) = resolved;
            var portable = parseResult.GetValue(s_portable);
            var outputDir = Path.Combine(directory, config.OutputPath);
            if (portable)
            {
                outputDir = Path.TrimEndingDirectorySeparator(outputDir) + "-portable";
            }

            AnsiConsole.MarkupLineInterpolated($"[dim]Environment: [cyan]{envName}[/] Target: [cyan]{target.DisplayName}[/][/]\n");

            if (portable)
            {
                if (target is not IPortableTarget)
                {
                    AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {target.DisplayName} has no files that run without Deployify: --portable is for Docker Compose.");
                    return 1;
                }

                config.ParameterSource = new WithheldSecretsParameterSource(ParameterResolution.For(config));
            }

            var manifest = await resolved.LoadManifestAsync(ct);
            if (manifest is null)
            {
                return 1;
            }

            // The errors were reported when the manifest was loaded. Generating anyway would write
            // each parameter's placeholder into the artifacts as its value.
            if (resolved.ManifestAudit.MissingValues.Count > 0)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]✗[/] {resolved.ManifestAudit.MissingValues.Count} parameter(s) have no value; nothing was generated.");
                return 1;
            }

            IReadOnlyList<string> paths;
            try
            {
                paths = await ConsoleStatus.RunAsync("Generating artifacts...",
                    () => portable
                        ? ((IPortableTarget)target).GeneratePortableAsync(manifest, resolved.Jobs, config, outputDir, ct)
                        : target.GenerateAsync(manifest, config, outputDir, ct));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] Generation failed: {ex.Message}");
                return 1;
            }

            AnsiConsole.MarkupLineInterpolated($"[green]✓[/] Generated {paths.Count} artifact(s) → [dim]{outputDir}[/]\n");
            foreach (var path in paths)
            {
                AnsiConsole.MarkupLineInterpolated($"  [dim]{Path.GetFileName(path)}[/]");
            }

            return 0;
        });

        return cmd;
    }
}
