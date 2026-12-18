using System;
using System.CommandLine;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Lifecycle;
using Deployify.Core.Rollouts;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>
/// Removes what Deployify deployed in an environment: every service that is both in the
/// environment's state and marked as Deployify's on the target, dependents first. Data is kept
/// by default (volumes, registry images, external secret stores). Running it again after a
/// failure continues where it stopped.
/// </summary>
public static class DestroyCommand
{
    public static Command Build()
    {
        var services = new Option<string[]>("--service", "-s")
        {
            Description = "Only destroy these services (comma-separated or repeated). Default: all of them.",
            AllowMultipleArgumentsPerToken = true
        };
        var keepSecrets = new Option<bool>("--keep-secrets")
        {
            Description = "Keep the services' platform-side secrets (Nomad variables, SSM parameters, Secrets Manager secrets).",
            DefaultValueFactory = _ => false
        };
        var volumes = new Option<bool>("--volumes")
        {
            Description = "Also remove data volumes (Compose, Nomad host volumes) and the databases some targets keep. They are kept by default.",
            DefaultValueFactory = _ => false
        };
        var autoApprove = new Option<bool>("--auto-approve")
        {
            Description = "Destroy without typing the environment name to confirm. Required when there is no interactive terminal.",
            DefaultValueFactory = _ => false
        };

        var cmd = new Command("destroy", "Remove everything Deployify deployed in an environment.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(GlobalOptions.DryRun);
        cmd.Options.Add(services);
        cmd.Options.Add(keepSecrets);
        cmd.Options.Add(volumes);
        cmd.Options.Add(autoApprove);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var dryRun = parseResult.GetValue(GlobalOptions.DryRun);
            ResolvedContext resolved;
            try
            {
                resolved = await DependencyInjection.ResolveAsync(
                    parseResult.GetValue(GlobalOptions.ProjectPath)!,
                    parseResult.GetValue(GlobalOptions.Environment),
                    parseResult.GetValue(GlobalOptions.Target), ct,
                    lockFor: dryRun ? null : "destroy",
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            await using var _ = resolved;
            return await RunAsync(resolved, new DestroyRun
            {
                Services = StateCli.SplitList(parseResult.GetValue(services)),
                KeepSecrets = parseResult.GetValue(keepSecrets),
                RemoveVolumes = parseResult.GetValue(volumes),
                AutoApprove = parseResult.GetValue(autoApprove),
                DryRun = dryRun
            }, ct);
        });

        return cmd;
    }

    /// <summary>What one destroy removes, and how it asks.</summary>
    internal sealed class DestroyRun
    {
        /// <summary>Only these services; empty for all of them.</summary>
        public IReadOnlyList<string> Services { get; init; } = [];

        public bool KeepSecrets { get; init; }

        public bool RemoveVolumes { get; init; }

        public bool AutoApprove { get; init; }

        public bool DryRun { get; init; }
    }

    /// <summary>
    /// Destroys the environment <paramref name="resolved"/> is for. Returns the exit code: 0 when
    /// it is gone (or there was nothing to remove), 1 otherwise.
    /// </summary>
    internal static async Task<int> RunAsync(ResolvedContext resolved, DestroyRun run, CancellationToken ct)
    {
        // Stops the run if its state lock runs out or is taken over (see StateLease).
        using var lockGuard = resolved.LinkToLock(ct);
        ct = lockGuard.Token;
        var (_, config, envName, _, target, _) = resolved;

        if (config.Protected)
        {
            AnsiConsole.MarkupLineInterpolated(
                $"[red]✗[/] Environment [cyan]{envName}[/] is protected. Set \"Protected\": false in deployify-state.json first if you really mean to destroy it.");
            return 1;
        }

        if (target.GetCapability<IResourceLifecycle>() is not { } lifecycle)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {target.DisplayName} doesn't support destroy yet.");
            return 1;
        }

        var only = run.Services;
        var options = new DeleteOptions
        {
            KeepSecrets = run.KeepSecrets,
            RemoveVolumes = run.RemoveVolumes
        };

        RemovalPlan plan;
        try
        {
            var inventory = await resolved.State.Inventory.LoadAsync(ct);
            var managed = await lifecycle.ListManagedAsync(config, ct);
            var known = inventory.Services.Select(s => s.Name).Concat(managed.Select(m => m.Name)).ToHashSet(StringComparer.Ordinal);
            if (only.FirstOrDefault(s => !known.Contains(s)) is { } unknown)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]✗[/] '{unknown}' is neither in {envName}'s state nor marked as Deployify's on {target.DisplayName}.");
                return 1;
            }

            plan = RemovalPlanner.Build(only.Count > 0 ? only : known, inventory, managed, envName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]✗[/] Could not find out what Deployify deployed: {ex.Message}");
            return 1;
        }

        // Environment-wide leftovers only go when the whole environment does and nothing of ours is left behind.
        var wholeEnvironment = only.Count == 0 && plan.NotInState.Count == 0 && plan.OtherEnvironment.Count == 0;

        AnsiConsole.MarkupLineInterpolated($"[bold]Destroy plan[/] for [cyan]{envName}[/] on {target.DisplayName}:");
        StateCli.PrintRemovalPlan(plan, "destroy");
        var kept = await lifecycle.DescribeKeptAsync(config, options, ct);
        if (kept.Count > 0)
        {
            AnsiConsole.MarkupLine("[dim]Kept:[/]");
            foreach (var k in kept)
            {
                AnsiConsole.MarkupLineInterpolated($"[dim]  · {k}[/]");
            }
        }

        if (plan.IsEmpty)
        {
            AnsiConsole.MarkupLine("Nothing to destroy.");
            if (!run.DryRun && only.Count == 0)
            {
                await ForgetExpiryAsync(resolved);
            }

            return 0;
        }

        if (run.DryRun)
        {
            AnsiConsole.MarkupLine("[yellow]Dry-run: nothing was removed.[/]");
            return 0;
        }

        if (!run.AutoApprove)
        {
            if (Console.IsInputRedirected || !AnsiConsole.Profile.Capabilities.Interactive)
            {
                AnsiConsole.MarkupLine("[red]✗[/] Destroy needs confirmation, but there is no interactive terminal. Pass [cyan]--auto-approve[/].");
                return 1;
            }

            var typed = await ConsolePrompts.AskAsync<string>(
                $"Type the environment name ([cyan]{Markup.Escape(envName)}[/]) to destroy it:", ct);
            if (typed.Trim() != envName)
            {
                AnsiConsole.MarkupLine("Aborted.");
                return 0;
            }
        }

        var result = await ServiceRemover.RunAsync(new RemovalRequest
        {
            Target = target,
            Lifecycle = lifecycle,
            Config = config,
            EnvironmentName = envName,
            State = resolved.State,
            Plan = plan,
            Operation = RolloutOperation.Destroy,
            Options = options,
            WholeEnvironment = wholeEnvironment,
            OnProgress = RolloutCli.Print
        }, ct);

        AnsiConsole.WriteLine();
        if (result.Succeeded)
        {
            AnsiConsole.MarkupLineInterpolated($"[green]Destroy complete.[/] {result.Deleted.Count} service(s) removed from [cyan]{envName}[/].");

            // What was deployed is gone (or partly gone), so drift checks have nothing to compare
            // against until the next deploy records a new baseline.
            try
            {
                await Core.Drift.DeployedBaselineStore.DeleteAsync(resolved.State, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[yellow]![/] Could not clear the drift baseline: {ex.Message}");
            }

            AnsiConsole.MarkupLineInterpolated($"[dim]Journal: {result.JournalPath ?? ""}[/]");
            await ForgetExpiryAsync(resolved);
            return 0;
        }

        AnsiConsole.MarkupLineInterpolated(
            $"[red]Destroy stopped at {result.FailedService ?? "?"}:[/] {result.Error ?? ""}");
        AnsiConsole.MarkupLine("[dim]Fix the cause and run destroy again; it continues with what is left.[/]");
        AnsiConsole.MarkupLineInterpolated($"[dim]Journal: {result.JournalPath ?? ""}[/]");
        return 1;
    }

    /// <summary>A destroyed environment has nothing left to expire.</summary>
    private static async Task ForgetExpiryAsync(ResolvedContext resolved)
    {
        try
        {
            await Core.State.EnvironmentExpiry.DeleteAsync(resolved.State, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLineInterpolated($"[yellow]![/] Could not remove the environment's expiry record: {ex.Message}");
        }
    }
}
