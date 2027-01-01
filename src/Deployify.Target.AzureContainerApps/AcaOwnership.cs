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
    string Service, string Id, string? Environment, bool Managed, string? DeployedSpec, string? DeployedLive, string Live)
{
    /// <summary>Dapr is on for the app.</summary>
    public bool DaprEnabled { get; init; }

    /// <summary>The app has ingress, public or internal.</summary>
    public bool HasIngress { get; init; }

    /// <summary>The ingress has ports next to its main one.</summary>
    public bool HasAdditionalPorts { get; init; }

    /// <summary>The app's own domains.</summary>
    public IReadOnlyList<AcaBoundDomain> CustomDomains { get; init; } = [];

    /// <summary>The app is in multiple-revision mode, as a canary or blue-green rollout needs.</summary>
    public bool MultipleRevisions { get; init; }

    /// <summary>The names of the app's secrets.</summary>
    public IReadOnlyList<string> SecretNames { get; init; } = [];
}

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

            var configuration = Object(Object(app, "properties"), "configuration");
            var ingress = Object(configuration, "ingress");
            result.Add(new AcaListedApp(
                service,
                app.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                Tag(EnvironmentTag),
                Tag(ManagedByTag) == ManagedByValue,
                Tag(AcaFingerprint.SpecTag),
                Tag(AcaFingerprint.LiveTag),
                AcaFingerprint.Live(app))
            {
                DaprEnabled = Object(configuration, "dapr") is { ValueKind: JsonValueKind.Object } dapr &&
                              dapr.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True,
                SecretNames = configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty("secrets", out var secrets) &&
                              secrets.ValueKind == JsonValueKind.Array
                    ? [.. secrets.EnumerateArray().Select(s => AcaJson.Str(s, "name")).OfType<string>()]
                    : [],
                HasIngress = ingress.ValueKind == JsonValueKind.Object,
                CustomDomains = AcaBoundDomain.Parse(ingress),
                HasAdditionalPorts = ingress.ValueKind == JsonValueKind.Object && ingress.TryGetProperty("additionalPortMappings", out var ports) &&
                                     ports.ValueKind == JsonValueKind.Array && ports.GetArrayLength() > 0,
                MultipleRevisions = string.Equals(AcaJson.Str(configuration, "activeRevisionsMode"), "Multiple", System.StringComparison.OrdinalIgnoreCase)
            });
        }

        return result;
    }

    /// <summary>The object named <paramref name="name"/>, or an undefined element when there is none.</summary>
    private static JsonElement Object(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
}
