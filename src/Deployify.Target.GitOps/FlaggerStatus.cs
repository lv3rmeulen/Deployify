using System;
using System.Text.Json;
using Deployify.Core.Interfaces;

namespace Deployify.Target.GitOps;

/// <summary>
/// What a deploy changed for Flagger, remembered from just before its commit: the Canary's
/// <c>status.lastAppliedSpec</c> (Flagger's hash of the version it last took up) and whether the
/// commit changed anything Flagger starts an analysis for (the Deployment, its ConfigMap or Secret).
/// </summary>
/// <param name="SpecBefore">The Canary's <c>lastAppliedSpec</c> before the commit; null when there was no Canary yet.</param>
/// <param name="ExpectsNewAnalysis">True when the commit changed something Flagger analyses.</param>
/// <param name="Grace">
/// How long to wait for Flagger to start that analysis before taking it that it saw nothing to
/// analyse (a change outside the pod template, say): Flagger looks once per analysis interval.
/// </param>
internal sealed record FlaggerExpectation(string? SpecBefore, bool ExpectsNewAnalysis, TimeSpan Grace)
{
    /// <summary>When Flux was first seen to have applied the commit; the grace runs from then.</summary>
    public DateTimeOffset? AppliedSeenAt { get; set; }
}

/// <summary>
/// Reads a Flagger <c>Canary</c>. Flux's own health check can't: a Canary reports its outcome in a
/// <c>Promoted</c> condition and <c>status.phase</c>, not the <c>Ready</c> condition kstatus reads,
/// so a Kustomization is Ready long before the analysis ends and stays Ready when Flagger rolls back.
/// </summary>
internal static class FlaggerStatus
{
    public const string Resource = "canaries.flagger.app";

    /// <summary>The Canary's <c>status.lastAppliedSpec</c>, or null.</summary>
    public static string? AppliedSpec(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("status", out var status) ? ArgoCdManifests.Get(status, "lastAppliedSpec") : null;
    }

    /// <summary>
    /// Healthy once Flagger has promoted the version this deploy committed (or, on a first deploy,
    /// initialized the primary); Failed when it rolled that version back; Progressing while it
    /// hasn't taken it up yet or is still analysing it.
    /// </summary>
    public static HealthObservation Evaluate(string? json, FlaggerExpectation? expected, DateTimeOffset now)
    {
        if (json is null)
        {
            return HealthObservation.Progressing("Flagger: the Canary doesn't exist yet");
        }

        using var doc = JsonDocument.Parse(json);
        var status = doc.RootElement.TryGetProperty("status", out var s) ? s : default;
        var phase = ArgoCdManifests.Get(status, "phase") ?? "Unknown";
        var spec = ArgoCdManifests.Get(status, "lastAppliedSpec");

        if (expected is { ExpectsNewAnalysis: true, SpecBefore: { } before } && spec == before)
        {
            // Flagger hasn't taken up the new version yet: what it reports is about the previous one.
            expected.AppliedSeenAt ??= now;
            if (now - expected.AppliedSeenAt < expected.Grace)
            {
                return HealthObservation.Progressing($"Flagger hasn't started analysing the new version yet ({phase})");
            }
        }

        return phase switch
        {
            "Succeeded" or "Initialized" => HealthObservation.Healthy($"Flagger: {phase.ToLowerInvariant()}"),
            "Failed" => HealthObservation.Failed($"Flagger rolled the canary back: {PromotedMessage(status) ?? "see the Canary's events"}"),
            _ => HealthObservation.Progressing($"Flagger: {phase}")
        };
    }

    private static string? PromotedMessage(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object || !status.TryGetProperty("conditions", out var conditions) ||
            conditions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var c in conditions.EnumerateArray())
        {
            if (ArgoCdManifests.Get(c, "type") == "Promoted")
            {
                return ArgoCdManifests.Get(c, "message");
            }
        }

        return null;
    }
}
