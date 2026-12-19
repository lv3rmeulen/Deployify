using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Deployments;
using Deployify.Core.Models;
using Deployify.Core.Services;
using Deployify.Core.State;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>
/// <c>deployify env expire</c>: destroys the environments whose <see cref="EnvironmentConfig.Ttl"/>
/// has run out since their last deploy. It finds them in the state backends of the environments
/// that have a Ttl, so a PR environment that only ever existed in a CI run (added with
/// <c>env add pr-12 --extends preview</c> and never saved) is found too, and rebuilt from the
/// environment it extended to be destroyed.
/// </summary>
internal static class EnvExpireCommand
{
    /// <summary>One environment the state backends know a last deploy of.</summary>
    internal sealed record Candidate(
        string Environment, string? Extends, DateTimeOffset LastDeployAt, DateTimeOffset? ExpiresAt, string? Skip)
    {
        public bool Expired(DateTimeOffset now) => Skip is null && ExpiresAt <= now;
    }

    public static Command Build()
    {
        var volumes = new Option<bool>("--volumes")
        {
            Description = "Also remove the expired environments' data (volumes, databases), as destroy --volumes does.",
            DefaultValueFactory = _ => false
        };
        var keepSecrets = new Option<bool>("--keep-secrets")
        {
            Description = "Keep the services' platform-side secrets, as destroy --keep-secrets does.",
            DefaultValueFactory = _ => false
        };
        var autoApprove = new Option<bool>("--auto-approve")
        {
            Description = "Destroy the expired environments without asking. Required when there is no interactive terminal.",
            DefaultValueFactory = _ => false
        };

        var cmd = new Command("expire",
            "Destroy the environments whose Ttl has run out since their last deploy. --dry-run lists them.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(GlobalOptions.DryRun);
        cmd.Options.Add(volumes);
        cmd.Options.Add(keepSecrets);
        cmd.Options.Add(autoApprove);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var projectPath = parseResult.GetValue(GlobalOptions.ProjectPath)!;
            var start = File.Exists(projectPath) ? Path.GetDirectoryName(Path.GetFullPath(projectPath))! : Path.GetFullPath(projectPath);
            if (DeploymentSessionResolver.FindStateDirectory(start) is not { } directory)
            {
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]✗[/] {DeploymentSessionResolver.StateFileName} not found in '{start}' or any parent directory.");
                return 1;
            }

            IReadOnlyList<Candidate> candidates;
            try
            {
                var file = await new StateManager().LoadFileAsync(directory, ct);
                candidates = await FindAsync(file, directory, StateCli.Warn, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            var now = DateTimeOffset.UtcNow;
            Print(candidates, now);
            var expired = candidates.Where(c => c.Expired(now)).ToList();
            if (expired.Count == 0)
            {
                AnsiConsole.MarkupLine("Nothing has expired.");
                return 0;
            }

            if (parseResult.GetValue(GlobalOptions.DryRun))
            {
                AnsiConsole.MarkupLineInterpolated($"[yellow]Dry-run:[/] {expired.Count} environment(s) would be destroyed.");
                return 0;
            }

            if (!parseResult.GetValue(autoApprove))
            {
                if (Console.IsInputRedirected || !AnsiConsole.Profile.Capabilities.Interactive)
                {
                    AnsiConsole.MarkupLine("[red]✗[/] Destroying needs confirmation, but there is no interactive terminal. Pass [cyan]--auto-approve[/].");
                    return 1;
                }

                if (!await ConsolePrompts.ConfirmAsync(
                        $"Destroy {expired.Count} expired environment(s) ({Markup.Escape(string.Join(", ", expired.Select(e => e.Environment)))})?", false, ct))
                {
                    AnsiConsole.MarkupLine("Aborted.");
                    return 0;
                }
            }

            var failed = new List<string>();
            foreach (var candidate in expired)
            {
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLineInterpolated($"[bold]Expiring[/] [cyan]{candidate.Environment}[/]");
                if (await ExpireAsync(candidate, projectPath, parseResult, volumes, keepSecrets, ct) != 0)
                {
                    failed.Add(candidate.Environment);
                }
            }

            AnsiConsole.WriteLine();
            if (failed.Count == 0)
            {
                AnsiConsole.MarkupLineInterpolated($"[green]Expired {expired.Count} environment(s).[/]");
                return 0;
            }

            AnsiConsole.MarkupLineInterpolated(
                $"[red]{failed.Count} of {expired.Count} expired environment(s) weren't destroyed:[/] {string.Join(", ", failed)}. Run env expire again.");
            return 1;
        });

        return cmd;
    }

    /// <summary>Destroys one expired environment, after checking under its lock that no deploy came in between.</summary>
    private static async Task<int> ExpireAsync(
        Candidate candidate, string projectPath, ParseResult parseResult, Option<bool> volumes, Option<bool> keepSecrets,
        CancellationToken ct)
    {
        ResolvedContext resolved;
        try
        {
            resolved = await DependencyInjection.ResolveAsync(projectPath, candidate.Environment, null, ct,
                lockFor: "expire", allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified),
                extendsIfMissing: candidate.Extends);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
            return 1;
        }

        await using var _ = resolved;
        if (await resolved.State.Backend.ReadAsync(EnvironmentExpiry.Key(resolved.State), ct) is { } blob &&
            System.Text.Json.JsonSerializer.Deserialize<ExpiryRecord>(blob.Data) is { } current &&
            current.LastDeployAt > candidate.LastDeployAt)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]{candidate.Environment} was deployed again meanwhile; kept.[/]");
            return 0;
        }

        return await DestroyCommand.RunAsync(resolved, new DestroyCommand.DestroyRun
        {
            RemoveVolumes = parseResult.GetValue(volumes),
            KeepSecrets = parseResult.GetValue(keepSecrets),
            AutoApprove = true
        }, ct);
    }

    /// <summary>
    /// The environments the state backends hold a last deploy of, with when they expire. Only the
    /// backends of environments that have a Ttl are asked, and an environment's Ttl is read from
    /// its settings now, never from the record. An environment the state file lists expires only
    /// by a Ttl it sets itself; one it doesn't list (a PR environment from a CI run) by the Ttl of
    /// the environment it extended.
    /// </summary>
    internal static async Task<IReadOnlyList<Candidate>> FindAsync(
        DeployifyStateFile file, string stateDirectory, Action<string>? onWarning, CancellationToken ct)
    {
        var backends = new Dictionary<string, (IStateBackend Backend, string Prefix)>(StringComparer.Ordinal);
        foreach (var (_, config) in file.Environments)
        {
            if (EnvironmentExpiry.TtlOf(config) is null)
            {
                continue;
            }

            var (key, backend, prefix) = Backend(config, stateDirectory);
            backends.TryAdd(key, (backend, prefix));
        }

        var candidates = new Dictionary<string, Candidate>(StringComparer.Ordinal);
        foreach (var (key, (backend, prefix)) in backends)
        {
            foreach (var (record, _) in await EnvironmentExpiry.ListAsync(backend, prefix, onWarning, ct))
            {
                if (!candidates.ContainsKey(record.Environment))
                {
                    candidates[record.Environment] = Judge(file, stateDirectory, key, record);
                }
            }
        }

        return [.. candidates.Values.OrderBy(c => c.ExpiresAt ?? DateTimeOffset.MaxValue).ThenBy(c => c.Environment, StringComparer.Ordinal)];
    }

    /// <summary>When a record's environment expires, or why it is left alone.</summary>
    private static Candidate Judge(DeployifyStateFile file, string stateDirectory, string backendKey, ExpiryRecord record)
    {
        Candidate Skipped(string reason) => new(record.Environment, record.Extends, record.LastDeployAt, null, reason);

        EnvironmentConfig config;
        if (file.Environments.TryGetValue(record.Environment, out var own))
        {
            if (own.Abstract)
            {
                return Skipped("abstract");
            }

            config = own;
        }
        else if (record.Extends is { } baseName && file.Environments.TryGetValue(baseName, out var baseConfig))
        {
            config = StateManager.CreateExtending(baseConfig, baseName, record.Environment);
        }
        else
        {
            return Skipped(record.Extends is null
                ? "not in deployify-state.json"
                : $"neither it nor '{record.Extends}', which it extended, is in deployify-state.json");
        }

        // Its state must be where the record was found, or destroy would work on other state.
        if (Backend(config, stateDirectory).Key != backendKey)
        {
            return Skipped("its state is in another backend now");
        }

        if (!EnvironmentExpiry.TryParseTtl(config.Ttl, out var ttl, out var error))
        {
            return Skipped(error!);
        }

        if (ttl is null)
        {
            return Skipped("no Ttl");
        }

        // A listed environment that only inherits its Ttl (staging extending a base that PR
        // environments extend too) wasn't meant to be destroyed: it has to set the Ttl itself.
        if (own is not null && !EnvironmentExpiry.SetsOwnTtl(own))
        {
            return Skipped($"its Ttl is inherited from '{own.Extends}'; set ttl in {record.Environment} itself to let it expire");
        }

        if (config.Protected)
        {
            return Skipped("protected");
        }

        return new Candidate(record.Environment, record.Extends, record.LastDeployAt, record.LastDeployAt + ttl.Value, null);
    }

    /// <summary>The state backend an environment uses, with a key that is the same for the same backend and prefix.</summary>
    private static (string Key, IStateBackend Backend, string Prefix) Backend(EnvironmentConfig config, string stateDirectory)
    {
        var state = config.State ?? new StateBackendConfig();
        var backend = StateBackendFactory.Create(state, stateDirectory);
        var prefix = state.Prefix?.Trim('/') ?? "";
        return ($"{backend.Description}|{prefix}", backend, prefix);
    }

    private static void Print(IReadOnlyList<Candidate> candidates, DateTimeOffset now)
    {
        if (candidates.Count == 0)
        {
            AnsiConsole.MarkupLine("[dim]No environment with a Ttl has been deployed.[/]");
            return;
        }

        var table = new Table().Border(TableBorder.Rounded)
            .AddColumn("Environment").AddColumn("Last deploy").AddColumn("Expires");
        foreach (var c in candidates)
        {
            var name = Markup.Escape(c.Environment) + (c.Extends is { } e ? $" [dim]← {Markup.Escape(e)}[/]" : "");
            var expires = c.Skip is { } skip ? $"[dim]never ({Markup.Escape(skip)})[/]"
                : c.Expired(now) ? $"[red]expired {Markup.Escape(EnvironmentExpiry.Describe(now - c.ExpiresAt!.Value))} ago[/]"
                : $"in {Markup.Escape(EnvironmentExpiry.Describe(c.ExpiresAt!.Value - now))}";
            table.AddRow(name, c.LastDeployAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture), expires);
        }

        AnsiConsole.Write(table);
    }
}
