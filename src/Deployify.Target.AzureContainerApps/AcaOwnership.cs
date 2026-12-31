using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Deployify.Target.AzureContainerApps;

/// <summary>A Container App carrying Deployify's ownership tag.</summary>
public sealed record AcaManagedApp(string Name, string Id, string? Environment);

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
    /// The tagged apps in an <c>az containerapp list</c> response that run this prefix's services
    /// (see <see cref="AcaNames"/>), each named after its service.
    /// </summary>
    public static IReadOnlyList<AcaManagedApp> ParseManaged(string listJson, string? appPrefix = null)
        => [.. ParseApps(listJson, appPrefix).Where(a => a.Managed).Select(a => new AcaManagedApp(a.Service, a.Id, a.Environment))];

    /// <summary>The services of this prefix that have an app in an <c>az containerapp list</c> response, tagged or not.</summary>
    public static IReadOnlyList<string> ParseServices(string listJson, string? appPrefix = null)
        => [.. ParseApps(listJson, appPrefix).Select(a => a.Service)];

    private static List<(string Service, string Id, string? Environment, bool Managed)> ParseApps(string listJson, string? appPrefix)
    {
        using var doc = JsonDocument.Parse(listJson);
        var result = new List<(string, string, string?, bool)>();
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

            result.Add((service, app.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "", Tag(EnvironmentTag),
                Tag(ManagedByTag) == ManagedByValue));
        }

        return result;
    }
}
