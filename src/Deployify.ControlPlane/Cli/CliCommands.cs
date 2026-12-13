using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.State;

namespace Deployify.ControlPlane.Cli;

/// <summary>The CLI commands the control plane runs, and how it reads their <c>--output json</c>.</summary>
public static class CliCommands
{
    /// <summary>The commands a request's run consists of, in order. A run stops at the first that fails.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> ForRun(DeploymentRequest request, EnvironmentPolicy policy)
    {
        var signature = policy.RequireSignature ? new[] { "--require-signature" } : [];
        return request.Kind switch
        {
            // Each command is held to what its preview reported (see Preview.Fingerprints): apply to
            // the plan, promote to its dry run, rollback to its dry run.
            RequestKind.Promote =>
            [
                [
                    "promote", "--from", request.FromEnvironment!, "--to", request.Environment,
                    .. Tag(request.ImageTag), .. signature, .. Expect(request, "promote")
                ],
                ["apply", "--env", request.Environment, "--auto-approve", "--require-digest", .. signature, .. Expect(request, "plan")]
            ],
            RequestKind.Rollback =>
            [
                [
                    "rollback", "--env", request.Environment, "--auto-approve", .. Rollout(request.RolloutId), .. signature,
                    .. Expect(request, "rollback")
                ]
            ],
            _ => throw new NotSupportedException($"Unknown request kind {request.Kind}.")
        };
    }

    /// <summary>The commands that preview a request, run when it is made. They change nothing.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> ForPreview(RequestKind kind, string environment, string? from,
        string? imageTag, EnvironmentPolicy policy, string? rolloutId = null) => kind switch
    {
        RequestKind.Promote =>
        [
            [
                "promote", "--from", from!, "--to", environment, "--dry-run", "--output", "json",
                .. Tag(imageTag), .. policy.RequireSignature ? new[] { "--require-signature" } : []
            ],
            ["plan", "--env", environment, "--output", "json"]
        ],
        // The dry run names the rollout and what it restores, and with RequireSignature checks the
        // images that brings back, so a rollback that would be refused is refused before approval.
        RequestKind.Rollback =>
        [
            [
                "rollback", "--env", environment, "--dry-run", "--output", "json",
                .. Rollout(rolloutId), .. policy.RequireSignature ? new[] { "--require-signature" } : []
            ]
        ],
        _ => throw new NotSupportedException($"Unknown request kind {kind}.")
    };

    public static IReadOnlyList<string> DriftCheck => ["drift", "--all", "--no-notify", "--output", "json"];

    /// <summary>
    /// <c>--expect-fingerprint</c> with the fingerprint <paramref name="command"/>'s preview reported.
    /// A request without one (made before previews reported them) or with one that isn't (its
    /// stored record was changed) can't run: it would no longer be held to what was approved.
    /// </summary>
    private static string[] Expect(DeploymentRequest request, string command)
        => request.Preview?.Fingerprints.GetValueOrDefault(command) is { } fingerprint &&
           Core.Deployments.DeploymentFingerprint.IsFingerprint(fingerprint)
            ? ["--expect-fingerprint", fingerprint]
            : throw new InvalidOperationException(
                $"This request has no valid fingerprint of its '{command}' preview, so it can't be held to what was approved. " +
                "Cancel it and make it again.");

    // Checked again here, not only when a request is made: a stored request could have been changed
    // in the state backend since, and a value that looks like an option must never reach the CLI.
    private static string[] Tag(string? tag)
        => string.IsNullOrWhiteSpace(tag) ? []
            : RequestInputRules.WhyNotImageTag(tag.Trim()) is { } problem ? throw new InvalidOperationException(problem)
            : ["--image-tag", tag.Trim()];

    private static string[] Rollout(string? id)
        => string.IsNullOrWhiteSpace(id) ? []
            : RequestInputRules.WhyNotRolloutId(id.Trim()) is { } problem ? throw new InvalidOperationException(problem)
            : ["--rollout", id.Trim()];

    /// <summary>
    /// The JSON envelope a command wrote to stdout (see the JSON output reference), or null when
    /// stdout isn't one: the CLI couldn't start, or is too old for <c>--output json</c>.
    /// </summary>
    public static JsonObject? Envelope(string stdout)
    {
        try
        {
            return JsonNode.Parse(stdout) is JsonObject o && o["schemaVersion"] is not null ? o : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The envelope's diagnostics, and its error when it has one that isn't among them.</summary>
    public static IEnumerable<PreviewMessage> Messages(JsonObject envelope, string source)
    {
        var messages = (envelope["diagnostics"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(d => new PreviewMessage(Str(d, "severity") ?? "info", Str(d, "message") ?? "", source))
            .Where(m => m.Text.Length > 0)
            .ToList();
        if (Str(envelope, "error") is { } error && messages.All(m => m.Text != error))
        {
            messages.Add(new PreviewMessage("error", error, source));
        }

        return messages;
    }

    public static IReadOnlyList<PreviewImage> PromoteImages(JsonObject envelope)
        => [.. (envelope["result"]?["images"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(i => new PreviewImage(
                Str(i, "service") ?? "", Str(i, "repository") ?? "", Str(i, "tag") ?? "", Str(i, "digest"),
                i["needsCopy"]?.GetValue<bool>() ?? false,
                i["signatureVerified"] is JsonValue v && v.TryGetValue<bool>(out var verified) ? verified : null,
                Str(i, "problem")))];

    public static string? PromoteTag(JsonObject envelope) => Str(envelope["result"] as JsonObject, "imageTag");

    /// <summary>The <c>fingerprint</c> a preview document reports (plan, promote, rollback); null when it has none.</summary>
    public static string? Fingerprint(JsonObject envelope) => Str(envelope["result"] as JsonObject, "fingerprint");

    public static PlanSummary? Plan(JsonObject envelope)
    {
        if (envelope["result"] is not JsonObject r)
        {
            return null;
        }

        static IReadOnlyList<string> Names(JsonNode? node) => [.. (node as JsonArray ?? [])
            .Select(n => n is JsonObject o ? Str(o, "service") : n?.GetValue<string>())
            .OfType<string>()];

        return new PlanSummary(Names(r["create"]), Names(r["update"]), Names(r["delete"]), Names(r["unchanged"]),
            Names(r["unknown"]), Bool(r, "deletesOnApply"), Bool(r, "blocked"), Str(r, "blockedReason"));
    }

    /// <summary>What a <c>rollback --dry-run</c> document says the rollback would do; null when it has no result.</summary>
    public static RollbackPreview? Rollback(JsonObject envelope)
        => envelope["result"] is JsonObject r && Str(r, "rolloutId") is { } id
            ? new RollbackPreview(
                id,
                Str(r, "state"),
                DateTimeOffset.TryParse(Str(r, "startedAt"), out var at) ? at : null,
                [.. (r["services"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new PreviewRestore(
                    Str(s, "service") ?? "", Str(s, "revision"), Bool(s, "removes")))],
                Bool(r, "newerRollouts"),
                r["signaturesVerified"] is JsonValue v && v.TryGetValue<bool>(out var verified) ? verified : null)
            : null;

    /// <summary>Each environment's result in a <c>drift --all</c> document.</summary>
    public static IReadOnlyList<DriftReport> DriftReports(JsonObject envelope, DateTimeOffset fallbackTime)
        => [.. (envelope["result"]?["environments"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(e => Str(e, "environment") is not null)
            .Select(e => new DriftReport(
                Str(e, "environment")!,
                Pascal(Str(e, "status") ?? "unknown"),
                DateTimeOffset.TryParse(Str(e, "checkedAt"), out var at) ? at : fallbackTime,
                [.. (e["entries"] as JsonArray ?? []).OfType<JsonObject>().Select(x => new DriftEntryView(
                    Str(x, "service") ?? "", Pascal(Str(x, "kind") ?? "unknown"), Str(x, "field"), Str(x, "live"), Str(x, "deployed")))],
                Str(e, "reason")))];

    private static string? Str(JsonObject? o, string name)
        => o?[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool Bool(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary><c>inSync</c> → <c>InSync</c>, the way the Core enums spell it.</summary>
    private static string Pascal(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];
}

/// <summary>What <c>rollback --dry-run --output json</c> reported.</summary>
public sealed record RollbackPreview(string RolloutId, string? State, DateTimeOffset? StartedAt,
    IReadOnlyList<PreviewRestore> Services, bool NewerRollouts, bool? SignaturesVerified);
