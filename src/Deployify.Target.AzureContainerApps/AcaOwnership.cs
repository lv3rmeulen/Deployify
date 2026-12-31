using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Deployify.Target.AzureContainerApps;

/// <summary>A Container App carrying Deployify's ownership tag.</summary>
public sealed record AcaManagedApp(string Name, string Id, string? Environment);

/// <summary>
/// An app in a listing, named after its service: its ownership, the <see cref="AcaFingerprint"/> tags of
/// its last deploy, and the fingerprint of what it runs now.
/// </summary>
public sealed record AcaListedApp(
    string Service, string Id, string? Environment, bool Managed, string? DeployedSpec, string? DeployedLive, string Live);

/// <summary>
/// The Azure tags that mark a Container App as Deployify's. Apps are tagged after every deploy,
/// so apps from before tagging are adopted on their next deploy. Untagged apps are never
/// deleted by destroy or prune.
/// </summary>
public static class AcaOwnership
{
    public const string ManagedByTag = "deployify-managed-by";
    public const string ManagedByValue = "deployify";
    public const string EnvironmentTag = "deployify-env";

    /// <summary>The service an app runs, which differs from its name with an <c>appPrefix</c>.</summary>
    public const string ServiceTag = "deployify-service";

    /// <summary>
    /// Whether an app (or job) is this Deployify environment's: tagged as Deployify's, by this environment
    /// or by a Deployify from before environment tags.
    /// </summary>
    public static bool IsOurs(bool managed, string? environment, string? deployifyEnvironment)
        => managed && (environment is null || deployifyEnvironment is null || environment == deployifyEnvironment);

    /// <summary>
    /// The tagged apps in an <c>az containerapp list</c> response that run this prefix's services
    /// (see <see cref="AcaNames"/>), each named after its service.
    /// </summary>
    public static IReadOnlyList<AcaManagedApp> ParseManaged(string listJson, string? appPrefix = null)
        => [.. ParseList(listJson, appPrefix).Where(a => a.Managed).Select(a => new AcaManagedApp(a.Service, a.Id, a.Environment))];

    /// <summary>
    /// This prefix's jobs in an <c>az containerapp job list</c> response, tagged or not, each named after
    /// its service (the job of a run-once project). <see cref="AcaManagedApp"/>'s ownership is in <c>Managed</c>.
    /// </summary>
    public static IReadOnlyList<(AcaManagedApp Job, bool Managed)> ParseJobs(string listJson, string? appPrefix = null)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(listJson) ? "[]" : listJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("az containerapp job list did not return a list.");
        }

        var result = new List<(AcaManagedApp, bool)>();
        foreach (var job in doc.RootElement.EnumerateArray())
        {
            var tags = job.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            string? Tag(string name)
                => tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;

            if (AcaNames.Service(appPrefix, job.GetProperty("name").GetString()!, Tag(ServiceTag)) is not { } service)
            {
                continue;
            }

            result.Add((new AcaManagedApp(service, job.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "", Tag(EnvironmentTag)),
                Tag(ManagedByTag) == ManagedByValue));
        }

        return result;
    }

    /// <summary>The services of this prefix that have an app in an <c>az containerapp list</c> response, tagged or not.</summary>
    public static IReadOnlyList<string> ParseServices(string listJson, string? appPrefix = null)
        => [.. ParseList(listJson, appPrefix).Select(a => a.Service)];

    /// <summary>This prefix's apps in an <c>az containerapp list</c> response, with what diff compares.</summary>
    public static IReadOnlyList<AcaListedApp> ParseList(string listJson, string? appPrefix = null)
    {
        using var doc = JsonDocument.Parse(listJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("az containerapp list did not return a list.");
        }

        var result = new List<AcaListedApp>();
        foreach (var app in doc.RootElement.EnumerateArray())
        {
            var tags = app.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            string? Tag(string name)
                => tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;

            if (AcaNames.Service(appPrefix, app.GetProperty("name").GetString()!, Tag(ServiceTag)) is not { } service)
            {
                continue; // another environment's app
            }

            result.Add(new AcaListedApp(
                service,
                app.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                Tag(EnvironmentTag),
                Tag(ManagedByTag) == ManagedByValue,
                Tag(AcaFingerprint.SpecTag),
                Tag(AcaFingerprint.LiveTag),
                AcaFingerprint.Live(app)));
        }

        return result;
    }
}
