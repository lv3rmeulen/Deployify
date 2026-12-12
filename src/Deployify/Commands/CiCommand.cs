using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Deployments;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.Rollouts;
using Deployify.Core.Services;
using Spectre.Console;

namespace Deployify.Commands;

/// <summary>
/// Runs the full deployment pipeline in a single command, suitable for CI environments.
///
/// Steps executed in order:
///   1. generate — write artifacts from the manifest
///   2. validate — check artifacts against the target (skippable with --skip-validate)
///   3. plan — diff local artifacts against the live cluster
///   4. publish — build and push project images (skipped with --skip-apply or --no-publish)
///   5. apply — deploy to the target (skippable with --skip-apply)
///
/// With --require-signature, the signatures of the built images are verified between publish and apply.
///
/// When ci publishes and the configured image tag is "latest" (or empty), it tags the images
/// with the commit SHA instead, so each build deploys a new image and a rollback can return to
/// the previous one. --image-tag sets the tag; --allow-mutable-tag keeps "latest".
///
/// Any step failure aborts the pipeline and exits non-zero. With a health-gated rollout the
/// exit code tells what happened: 1 failed, 2 failed and rolled back, 3 rollback incomplete.
/// </summary>
public static class CiCommand
{
    public static Command Build()
    {
        var skipValidate = new Option<bool>("--skip-validate")
        {
            Description = "Skip the validate step (useful when the cluster is not reachable during CI).",
            DefaultValueFactory = _ => false
        };
        var skipApply = new Option<bool>("--skip-apply")
        {
            Description = "Stop after plan — generate and validate but do not publish or deploy.",
            DefaultValueFactory = _ => false
        };
        var noPublish = new Option<bool>("--no-publish")
        {
            Description = "Don't build and push project images; deploy images that were published elsewhere.",
            DefaultValueFactory = _ => false
        };
        var imageTag = new Option<string?>("--image-tag", "-i")
        {
            Description = "Tag for this run's images. Defaults to the configured tag, or the commit SHA when that is 'latest'."
        };
        var allowMutableTag = new Option<bool>("--allow-mutable-tag")
        {
            Description = "Publish and deploy with 'latest' when no commit SHA is available. Rollbacks then can't restore the previous image.",
            DefaultValueFactory = _ => false
        };
        var failOnChanges = new Option<bool>("--fail-on-changes")
        {
            Description = "Exit non-zero if the plan detects any create/update/delete changes (drift gating).",
            DefaultValueFactory = _ => false
        };
        var autoApprove = new Option<bool>("--auto-approve")
        {
            Description = "Deploy without asking for confirmation. Required when there is no interactive terminal.",
            DefaultValueFactory = _ => false
        };

        var cmd = new Command("ci",
            "Run the full generate → validate → plan → publish → apply pipeline for CI/CD.");
        cmd.Options.Add(GlobalOptions.ProjectPath);
        cmd.Options.Add(GlobalOptions.Environment);
        cmd.Options.Add(GlobalOptions.Target);
        cmd.Options.Add(GlobalOptions.AllowUnverified);
        cmd.Options.Add(skipValidate);
        cmd.Options.Add(skipApply);
        cmd.Options.Add(noPublish);
        cmd.Options.Add(imageTag);
        cmd.Options.Add(allowMutableTag);
        cmd.Options.Add(failOnChanges);
        cmd.Options.Add(autoApprove);
        cmd.Options.Add(GlobalOptions.Strict);
        cmd.Options.Add(GlobalOptions.RequireDigest);
        cmd.Options.Add(GlobalOptions.RequireSignature);
        RolloutCli.AddTo(cmd);
        StateCli.AddPruneOptions(cmd);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var projectPath = parseResult.GetValue(GlobalOptions.ProjectPath)!;
            var envOverride = parseResult.GetValue(GlobalOptions.Environment);
            var targetOpt = parseResult.GetValue(GlobalOptions.Target);
            var doSkipValidate = parseResult.GetValue(skipValidate);
            var doSkipApply = parseResult.GetValue(skipApply);
            var doFailOnChanges = parseResult.GetValue(failOnChanges);
            var doAutoApprove = parseResult.GetValue(autoApprove);
            var doNoPublish = parseResult.GetValue(noPublish);
            var tagOverride = parseResult.GetValue(imageTag);
            var doAllowMutableTag = parseResult.GetValue(allowMutableTag);
            var strict = parseResult.GetValue(GlobalOptions.Strict);
            var requireDigest = parseResult.GetValue(GlobalOptions.RequireDigest);
            var requireSignature = parseResult.GetValue(GlobalOptions.RequireSignature);

            ResolvedContext resolved;
            try
            {
                resolved = await DependencyInjection.ResolveAsync(projectPath, envOverride, targetOpt, ct,
                    lockFor: doSkipApply ? null : "ci",
                    allowUnverifiedPlugins: parseResult.GetValue(GlobalOptions.AllowUnverified));
            }
            catch (Exception ex)
            {
                AnsiConsole.MarkupLineInterpolated($"[red]✗[/] {ex.Message}");
                return 1;
            }

            await using var _ = resolved;

            // Stops the run if its state lock runs out or is taken over (see StateLease).
            using var lockGuard = resolved.LinkToLock(ct);
            ct = lockGuard.Token;
            var (_, config, envName, targetType, target, directory) = resolved;
            var prune = StateCli.PruneRequested(parseResult, config);
            var outputDir = Path.Combine(directory, config.OutputPath);

            AnsiConsole.MarkupLineInterpolated($"[bold]Deployify CI[/] — environment: [cyan]{envName}[/] target: [cyan]{target.DisplayName}[/]\n");

            var manifest = await resolved.LoadManifestAsync(ct);
            if (manifest is null || PlanOutput.AuditBlocks(resolved, strict))
            {
                return 1;
            }

            // A canary or blue-green that can't run stops the run before anything is published.
            if (!doSkipApply && await RolloutCli.StrategiesBlockAsync(parseResult, target, manifest, config, ct))
            {
                return 1;
            }

            // The tag is settled before generate, so the artifacts and the plan use it.
            var publishReason = doSkipApply ? "--skip-apply"
                : doNoPublish ? "--no-publish"
                : !manifest.Resources.Values.Any(r => r.IsBuiltImage) ? "no projects or Dockerfile builds"
                : null;
            if (!await SetImageTagAsync(config, tagOverride, publishes: publishReason is null, doAllowMutableTag,
                    resolved.AppHostDirectory, ct))
            {
                return 1;
            }

            // A run that publishes pins what it pushes; one that doesn't must find the digests.
            if (!doSkipApply && publishReason is not null && (
                    PlanOutput.UnpinnedBlocks(manifest, config, requireDigest) ||
                    PlanOutput.UnpinnedBlocks(manifest, config, requireSignature, SignatureCheck.Flag)))
            {
                return 1;
            }

            // ── Step 1: Generate ───────────────────────────────────────────────
            if (!await StepAsync("1/5 Generate", async stepCt =>
            {
                var paths = await target.GenerateAsync(manifest, config, outputDir, stepCt);
                AnsiConsole.MarkupLineInterpolated($"[dim] {paths.Count} artifact(s) written to {outputDir}[/]");
            }, ct))
            {
                return 1;
            }

            // ── Step 2: Validate ───────────────────────────────────────────────
            if (doSkipValidate)
            {
                AnsiConsole.MarkupLine("[dim]2/5 Validate — skipped[/]");
            }
            else if (!await StepAsync("2/5 Validate", async stepCt =>
            {
                var results = await target.ValidateAsync(manifest, config, outputDir, stepCt);
                var invalid = results.Where(r => !r.IsValid).ToList();
                if (invalid.Count > 0)
                {
                    foreach (var r in invalid)
                    {
                        foreach (var err in r.Errors)
                        {
                            AnsiConsole.MarkupLineInterpolated($"[dim] {r.ArtifactName}: {err}[/]");
                        }
                    }

                    throw new InvalidOperationException($"{invalid.Count} artifact(s) failed validation.");
                }

                AnsiConsole.MarkupLineInterpolated($"[dim] {results.Count} artifact(s) valid[/]");
            }, ct))
            {
                return 1;
            }

            // ── Step 3: Plan ───────────────────────────────────────────────────
            PlanResult? plan = null;
            if (!await StepAsync("3/5 Plan", async stepCt =>
            {
                plan = resolved.WithSkipped(await target.PlanAsync(manifest, config, outputDir, stepCt));
                AnsiConsole.MarkupLine(
                    $"[dim] +{plan.CreateCount} create / ~{plan.UpdateCount} update / -{plan.DeleteCount} delete" +
                    (plan.UnknownCount > 0 ? $" / ?{plan.UnknownCount} unchecked" : "") +
                    (plan.Skipped.Count > 0 ? $" / {plan.Skipped.Count} not deployed" : "") + "[/]");
                foreach (var u in plan.Unknown)
                {
                    AnsiConsole.MarkupLineInterpolated($"[dim]   ? {u.ServiceName}: {u.Reason}[/]");
                }

                StateCli.PrintLeftInPlace(plan, targetType, prune || doSkipApply);

                // A service that couldn't be checked may have drifted, so it counts as a change here.
                if (doFailOnChanges && !plan.IsUpToDate)
                {
                    throw new InvalidOperationException(
                        $"Plan detected changes ({plan.CreateCount} create, {plan.UpdateCount} update, " +
                        $"{plan.DeleteCount} delete, {plan.UnknownCount} could not be checked) and --fail-on-changes is set.");
                }
            }, ct))
            {
                return 1;
            }

            // ── Steps 4 and 5: Publish, Apply ──────────────────────────────────
            // Publishing waits for approval, so a declined run pushes nothing.
            if (doSkipApply)
            {
                AnsiConsole.MarkupLine("[dim]4/5 Publish — skipped[/]");
                AnsiConsole.MarkupLine("[dim]5/5 Apply — skipped[/]");
            }
            else if (!doAutoApprove && (Console.IsInputRedirected || !AnsiConsole.Profile.Capabilities.Interactive))
            {
                AnsiConsole.MarkupLine("[red]✗[/] Publishing and deploying need confirmation, but there is no interactive terminal. " +
                    "Pass [cyan]--auto-approve[/] to deploy from CI, or [cyan]--skip-apply[/] to stop after plan.");
                return 1;
            }
            else if (!doAutoApprove && !await ConsolePrompts.ConfirmAsync("Deploy these changes?", defaultValue: false, ct))
            {
                AnsiConsole.MarkupLine("[yellow]Apply cancelled.[/]");
                return 0;
            }
            else if (!await PublishStepAsync(publishReason, resolved, manifest, ct))
            {
                return 1;
            }
            // After publishing, so images this run pushed (and signed) are checked like promoted ones.
            else if (requireSignature &&
                     await SignatureCheck.BlocksAsync(manifest, config, envName, resolved.AppHostDirectory, ct))
            {
                return 1;
            }
            else if (!await StateCli.RecordDeploymentAsync(resolved, manifest, ct))
            {
                return 1;
            }
            else if (await RolloutCli.ResolveAsync(parseResult, target, config, ct) is { } gated)
            {
                AnsiConsole.MarkupLine("[bold] 5/5 Apply (health-gated)[/]");
                try
                {
                    await resolved.SaveGeneratedSecretsAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AnsiConsole.MarkupLineInterpolated($"[red] {ex.Message}[/]");
                    return 1;
                }

                var rolloutResult = await RolloutCli.RunAsync(
                    resolved, gated, manifest, outputDir, RolloutCli.ReadOptions(parseResult), ct);
                try
                {
                    await resolved.SaveSecretReferencesAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    AnsiConsole.MarkupLineInterpolated($"[yellow]![/] Could not record secret references: {ex.Message}");
                }

                await resolved.RecordReleaseAsync(ReleaseKind.Deploy, ReleaseRecorder.Outcome(rolloutResult.Outcome), manifest,
                    builtThisRun: publishReason is null, rolloutId: rolloutResult.RolloutId,
                    summary: rolloutResult.Outcome == RolloutOutcome.Succeeded ? null : rolloutResult.Reason,
                    ct: CancellationToken.None);

                if (rolloutResult.ExitCode != 0)
                {
                    return rolloutResult.ExitCode;
                }
            }
            else if (!await ApplyStepAsync(resolved, manifest, outputDir, builtThisRun: publishReason is null, ct))
            {
                return 1;
            }

            if (prune && !doSkipApply)
            {
                var pruned = await StateCli.PruneAsync(resolved, manifest, plan, parseResult.GetValue(StateCli.ForcePrune), ct);
                if (pruned != 0)
                {
                    return pruned;
                }
            }

            AnsiConsole.MarkupLine("\n[green]✓ CI pipeline complete.[/]");

            return 0;
        });

        return cmd;
    }

    /// <summary>
    /// Settles the image tag for this run. --image-tag wins. When the run publishes and the tag
    /// would be "latest" (or empty), the commit SHA is used instead; with no SHA available the
    /// run stops unless <paramref name="allowMutableTag"/> is set. Returns false to stop.
    /// </summary>
    internal static async Task<bool> SetImageTagAsync(
        EnvironmentConfig config, string? tagOverride, bool publishes, bool allowMutableTag, string directory,
        CancellationToken ct, Func<string, string?>? getEnvironmentVariable = null, IProcessRunner? runner = null)
    {
        var decision = await ImageTagPolicy.ApplyAsync(
            config, tagOverride, publishes, allowMutableTag, directory, getEnvironmentVariable, runner, ct);
        var shown = decision.Tag.Length == 0 ? "(none)" : decision.Tag;
        switch (decision.Outcome)
        {
            case ImageTagOutcome.NotPublishing:
                return true;
            case ImageTagOutcome.Immutable:
                AnsiConsole.MarkupLineInterpolated($"[dim]Image tag: {decision.Tag}[/]");
                return true;
            case ImageTagOutcome.CommitSha:
                AnsiConsole.MarkupLineInterpolated($"[dim]Image tag: {decision.Tag} (commit SHA from {decision.CommitSource})[/]");
                return true;
            case ImageTagOutcome.MutableAllowed when decision.FromOverride:
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]![/] Publishing with the mutable tag [cyan]{shown}[/]: a rollback can't restore the previous image.");
                return true;
            case ImageTagOutcome.MutableAllowed:
                AnsiConsole.MarkupLineInterpolated(
                    $"[yellow]![/] Publishing with the mutable tag [cyan]{shown}[/] ({decision.Reason}): a rollback can't restore the previous image.");
                return true;
            case ImageTagOutcome.MutableOverrideRefused:
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]✗[/] --image-tag {shown} is overwritten by every build, so a rollback can't restore the previous image. Use a tag that is unique to this build, or add --allow-mutable-tag.");
                return false;
            default:
                AnsiConsole.MarkupLineInterpolated(
                    $"[red]✗[/] ci publishes images, but the image tag is [cyan]{shown}[/] and no commit SHA is available: {decision.Reason}. Pass [cyan]--image-tag <tag>[/], or [cyan]--allow-mutable-tag[/] to publish {shown} anyway.");
                return false;
        }
    }

    /// <summary>
    /// Builds and pushes the images Deployify owns, then pins their digests in the artifacts;
    /// or says why that step is skipped.
    /// </summary>
    private static Task<bool> PublishStepAsync(
        string? skipReason, ResolvedContext resolved, AspireManifest manifest, CancellationToken ct)
    {
        if (skipReason is not null)
        {
            AnsiConsole.MarkupLineInterpolated($"[dim]4/5 Publish — skipped ({skipReason})[/]");
            return Task.FromResult(true);
        }

        return StepAsync("4/5 Publish", async stepCt =>
        {
            await resolved.Target.PublishAsync(manifest, resolved.Config, resolved.AppHostDirectory, stepCt);
            await resolved.RecordPublishedImagesAsync(manifest, stepCt);
            var pinned = resolved.Config.PublishedImages.Recorded.Count;
            if (pinned > 0)
            {
                AnsiConsole.MarkupInterpolated($"[dim]{pinned} image(s) pinned by digest[/] ");
            }
        }, ct);
    }

    /// <summary>
    /// Step 5 without a health gate: stores generated secrets, applies, and records the deploy in
    /// the release history whether it succeeded or not (but not when it failed before deploying).
    /// </summary>
    private static async Task<bool> ApplyStepAsync(
        ResolvedContext resolved, AspireManifest manifest, string outputDir, bool builtThisRun, CancellationToken ct)
    {
        string? failure = null;
        var deploying = false;
        var ok = await StepAsync("5/5 Apply", async stepCt =>
        {
            await resolved.SaveGeneratedSecretsAsync(stepCt);
            deploying = true;
            IReadOnlyList<DeploymentResult> results;
            try
            {
                results = await JobRunner.ApplyAsync(resolved.Target, manifest, resolved.Config, outputDir, resolved.Jobs,
                    RolloutCli.Print, ct: stepCt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = $"Apply failed: {ex.Message}";
                throw;
            }

            await resolved.SaveSecretReferencesAsync(stepCt);
            foreach (var r in results)
            {
                if (r.Success)
                {
                    AnsiConsole.MarkupLineInterpolated($"[dim] ✓ {r.ServiceName}[/]");
                }
                else
                {
                    AnsiConsole.MarkupLineInterpolated($"[dim] ✗ {r.ServiceName}: {r.Error ?? ""}[/]");
                }
            }

            if (results.Any(r => !r.Success))
            {
                failure = ApplyCommand.FailedServices(results);
                throw new InvalidOperationException($"{results.Count(r => !r.Success)} service(s) failed to deploy.");
            }
        }, ct);

        if (deploying)
        {
            await resolved.RecordReleaseAsync(ReleaseKind.Deploy, ok ? ReleaseOutcome.Succeeded : ReleaseOutcome.Failed,
                manifest, builtThisRun, summary: ok ? null : failure ?? "Apply failed.", ct: CancellationToken.None);
        }

        return ok;
    }

    private static async Task<bool> StepAsync(string label, Func<CancellationToken, Task> step, CancellationToken ct)
    {
        AnsiConsole.MarkupInterpolated($"[bold] {label}[/]... ");
        try
        {
            await step(ct);
            AnsiConsole.MarkupLine("[green]✓[/]");
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AnsiConsole.MarkupLine("[red]✗[/]");
            AnsiConsole.MarkupLineInterpolated($"[red] {ex.Message}[/]");
            return false;
        }
    }
}
