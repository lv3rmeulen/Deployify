using System;
using System.CommandLine;
using System.Linq;
using System.Threading;
using Deployify.Commands.Json;
using Deployify.Core.Deployments;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Rollouts;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>
/// Puts every service an earlier rollout touched back on the revision it ran before that
/// rollout, using the snapshots in its journal. Rolls back the latest rollout unless
/// <c>--rollout</c> names another one. With <c>--dry-run</c> it only says what it would restore,
/// and with <c>--require-signature</c> whether the images that brings back are signed.
/// </summary>
public static class RollbackCommand
{
    public static Command Build()
    {
        var rolloutId = new Option<string?>("--rollout")
        {
            Description = "Id of the rollout to undo (see 'deployify status'). Defaults to the latest one."
        };
        var autoApprove = new Option<bool>("--auto-approve")
        {
            Description = "Roll back without asking for confirmation. Required when there is no interactive terminal.",
            DefaultValueFactory = _ => false
        };

        var cmd = new Command("rollback", "Undo a rollout: restore the revisions that ran before it.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(GlobalOptions.RequireSignature);
        cmd.Options.Add(GlobalOptions.ExpectFingerprint);
        cmd.Options.Add(GlobalOptions.DryRun);
        cmd.Options.Add(GlobalOptions.Output);
        cmd.Options.Add(rolloutId);
        cmd.Options.Add(autoApprove);
        cmd.Options.Add(RolloutCli.HealthTimeout);
        cmd.Options.Add(RolloutCli.RollbackTimeout);

        cmd.SetAction((parseResult, ct) => JsonOutput.RunAsync(parseResult, "rollback", async json =>
        {
            var dryRun = parseResult.GetValue(GlobalOptions.DryRun);
            ResolvedContext resolved;
            try
            {
                // A dry run changes nothing, so it takes no lock: it can preview while another run deploys.
                resolved = await DependencyInjection.ResolveAsync(
                    parseResult.GetValue(GlobalOptions.ProjectPath)!,
                    parseResult.GetValue(GlobalOptions.Environment),
                    parseResult.GetValue(GlobalOptions.Target), ct, lockFor: dryRun ? null : "rollback",
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex)
            {
                ConsoleDeploymentReporter.Instance.Error(ex.Message);
                return 1;
            }

            await using var _ = resolved;
            json?.Use(resolved);

            // Stops the run if its state lock runs out or is taken over (see StateLease).
            using var lockGuard = resolved.LinkToLock(ct);
            ct = lockGuard.Token;

            if (resolved.Target.GetCapability<IRolloutTarget>() is not { } rollout)
            {
                ConsoleDeploymentReporter.Instance.Error($"{resolved.Target.DisplayName} has no health-gated rollouts, so there is nothing to roll back.");
                return 1;
            }

            // Destroy and prune journals record deletions; there is nothing in them to roll back.
            var rollouts = (await RolloutJournal.ListAsync(resolved.Directory, resolved.EnvName, ct))
                .Where(r => r.Record.Operation == RolloutOperation.Rollout).ToList();
            var wanted = parseResult.GetValue(rolloutId);
            var chosen = wanted is null
                ? rollouts.FirstOrDefault()
                : rollouts.FirstOrDefault(r => r.Record.Id == wanted);
            if (chosen.Record is null)
            {
                ConsoleDeploymentReporter.Instance.Error(wanted is null
                    ? $"No rollouts recorded for {resolved.EnvName}."
                    : $"Rollout '{wanted}' not found for {resolved.EnvName}. See 'deployify status'.");
                return 1;
            }

            var (path, record) = chosen;
            if (record.Target != resolved.Target.DisplayName)
            {
                ConsoleDeploymentReporter.Instance.Error(
                    $"Rollout {record.Id} went to {record.Target}, but this environment now deploys to {resolved.Target.DisplayName}.");
                return 1;
            }

            var toRestore = record.Services
                .Where(s => s.Snapshot is not null &&
                            s.State is not (ServiceRolloutState.RolledBack or ServiceRolloutState.RevertedByPlatform))
                .ToList();
            var requireSignature = parseResult.GetValue(GlobalOptions.RequireSignature);
            var newer = rollouts.TakeWhile(r => r.Record.Id != record.Id).Select(r => r.Record.Id).ToList();
            var fingerprint = DeploymentFingerprint.ForRollback(record.Id,
                toRestore.Select(s => (s.Name, s.Snapshot!.Existed ? s.Snapshot.Revision : null)), newer);
            bool? signaturesVerified = null;
            void SetResult(bool rolledBack) => json?.Result = new JsonRollback(
                record.Id, JsonOutput.Name(record.State), record.StartedAt, dryRun, rolledBack,
                [.. toRestore.Select(s => new JsonRollbackService(
                    s.Name, s.Snapshot!.Existed ? s.Snapshot.Revision : null, Removes: !s.Snapshot.Existed))],
                NewerRollouts: rollouts.Count > 0 && rollouts[0].Record.Id != record.Id,
                signaturesVerified,
                fingerprint);

            // Held to what was previewed, newer rollouts included: refuse before anything is checked or restored.
            if (Fingerprints.Blocks(parseResult.GetValue(GlobalOptions.ExpectFingerprint), fingerprint,
                    $"What rolling back {record.Id} would undo"))
            {
                SetResult(rolledBack: false);
                return 1;
            }

            if (toRestore.Count == 0)
            {
                SetResult(rolledBack: false);
                AnsiConsole.MarkupLineInterpolated($"Rollout {record.Id} has nothing left to roll back ({record.State}).");
                return 0;
            }

            AnsiConsole.MarkupLineInterpolated(
                $"Rollout [cyan]{record.Id}[/] ({record.State}, started {record.StartedAt.ToLocalTime():g}) will be undone:");
            foreach (var s in toRestore)
            {
                var to = s.Snapshot!.Existed ? $"back to {s.Snapshot.Revision}" : "taken out of service (new in this rollout)";
                AnsiConsole.MarkupLineInterpolated($"  {s.Name}: {to}");
            }

            if (rollouts.Count > 0 && rollouts[0].Record.Id != record.Id)
            {
                ConsoleDeploymentReporter.Instance.Warn("Newer rollouts exist; their changes to these services will be undone too.");
            }

            // The revisions being restored run older images: they must be signed, like what apply deploys.
            if (requireSignature)
            {
                signaturesVerified = !await SignatureCheck.BlocksRollbackAsync(resolved, record.Id,
                    [.. toRestore.Where(s => s.Snapshot!.Existed).Select(s => s.Name)], ct);
                if (signaturesVerified == false)
                {
                    SetResult(rolledBack: false);
                    return 1;
                }
            }

            // A rollback restores each service and then waits for it to be healthy, as a rollout
            // does: where a rollout can't run (a CLI or token missing, Argo CD's autoSync off,
            // GitOps push off), the rollback would change things and then fail or time out.
            // A dry run says so too, so a preview never offers a rollback that can't run.
            if (await rollout.GetUnavailableReasonAsync(resolved.Config, ct) is { } unavailable)
            {
                SetResult(rolledBack: false);
                ConsoleDeploymentReporter.Instance.Error(
                    $"Can't roll back {record.Id} on {resolved.Target.DisplayName}: {unavailable}. Nothing was changed.");
                return 1;
            }

            if (dryRun)
            {
                SetResult(rolledBack: false);
                AnsiConsole.MarkupLine("[dim]Dry run: nothing was rolled back.[/]");
                return 0;
            }

            if (!parseResult.GetValue(autoApprove))
            {
                if (json is not null || Console.IsInputRedirected || !AnsiConsole.Profile.Capabilities.Interactive)
                {
                    ConsoleDeploymentReporter.Instance.Error("Rollback needs confirmation, but there is no interactive terminal. Pass --auto-approve.");
                    return 1;
                }

                if (!await ConsolePrompts.ConfirmAsync("Roll back?", defaultValue: false, ct))
                {
                    AnsiConsole.MarkupLine("Aborted.");
                    return 0;
                }
            }

            RolloutJournal journal;
            try
            {
                journal = await RolloutJournal.OpenAsync(resolved.Directory, path, ct, resolved.State.JournalSink);
            }
            catch (InvalidOperationException ex)
            {
                ConsoleDeploymentReporter.Instance.Error(ex.Message);
                return 1;
            }

            await using (journal)
            {
                // The journal on disk is the one to update; match its service records by name.
                var services = toRestore.Select(s => journal.Record.Service(s.Name)).ToList();
                await journal.LogAsync(null, "manual rollback requested");

                var options = new RolloutOptions
                {
                    HealthTimeout = TimeSpan.FromSeconds(Math.Max(1, parseResult.GetValue(RolloutCli.HealthTimeout))),
                    RollbackTimeout = TimeSpan.FromSeconds(Math.Max(1, parseResult.GetValue(RolloutCli.RollbackTimeout)))
                };
                var ok = await RolloutEngine.RollBackAsync(rollout, resolved.Config, options, journal, services,
                    (kind, service, message) => RolloutCli.Print(new RolloutProgress(kind, service, message)));

                journal.Record.State = ok ? RolloutState.RolledBack : RolloutState.RollbackFailed;
                journal.Record.FinishedAt = DateTimeOffset.UtcNow;
                await journal.SaveAsync(CancellationToken.None);

                var names = string.Join(", ", services.Select(s => s.Name));
                await resolved.RecordReleaseAsync(ReleaseKind.Rollback, ok ? ReleaseOutcome.Succeeded : ReleaseOutcome.Failed,
                    manifest: null, rolloutId: record.Id,
                    summary: ok
                        ? $"Undid rollout {record.Id}: {names} restored."
                        : $"Rollback of rollout {record.Id} did not complete: " +
                          string.Join(", ", services.Where(s => s.State == ServiceRolloutState.RollbackFailed).Select(s => s.Name)),
                    ct: CancellationToken.None);

                SetResult(rolledBack: ok);
                AnsiConsole.WriteLine();
                if (ok)
                {
                    AnsiConsole.MarkupLineInterpolated($"[green]Rollback complete.[/] {services.Count} service(s) restored in [cyan]{resolved.EnvName}[/].");
                    return 0;
                }

                var stuck = string.Join(", ", services.Where(s => s.State == ServiceRolloutState.RollbackFailed).Select(s => s.Name));
                ConsoleDeploymentReporter.Instance.Error($"Rollback did not complete. Check these services by hand: {stuck}");
                return 3;
            }
        }));

        return cmd;
    }
}
