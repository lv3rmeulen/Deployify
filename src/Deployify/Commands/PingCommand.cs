using System;
using System.CommandLine;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>Checks that the environment's target can be reached, without reading the AppHost or changing anything.</summary>
public static class PingCommand
{
    public static Command Build()
    {
        var cmd = new Command("ping",
            "Check that the environment's target can be reached with its settings and credentials. Changes nothing, and exits with 1 when it can't.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);

        cmd.SetAction(async (parseResult, ct) =>
        {
            ResolvedContext resolved;
            try
            {
                resolved = await DependencyInjection.ResolveAsync(
                    parseResult.GetValue(GlobalOptions.ProjectPath)!,
                    parseResult.GetValue(GlobalOptions.Environment),
                    parseResult.GetValue(GlobalOptions.Target), ct,
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            await using var session = resolved;
            var (_, config, envName, _, target, _) = resolved;
            AnsiConsole.MarkupLineInterpolated($"[dim]Environment: [cyan]{envName}[/] Target: [cyan]{target.DisplayName}[/] → {resolved.DisplayAddress}[/]\n");

            bool ok;
            string? error;
            try
            {
                (ok, error) = await target.PingAsync(config, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                (ok, error) = (false, ex.Message); // settings the target can't use, such as an invalid name
            }

            if (ok)
            {
                AnsiConsole.MarkupLineInterpolated($"[green]✓[/] {target.DisplayName} can be reached.");
                return 0;
            }

            AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {target.DisplayName} can't be reached: {error ?? "no reason given"}");
            return 1;
        });

        return cmd;
    }
}
