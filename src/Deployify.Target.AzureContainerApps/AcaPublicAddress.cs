using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// How other apps call an app whose ingress only takes HTTPS. Such an app, a public one by default, may send a call to
/// <c>http://&lt;app&gt;</c> on to <c>https://&lt;app&gt;</c>, a name its certificate isn't for. So its callers get its full
/// address, <c>https://&lt;app&gt;.&lt;default domain&gt;</c>, as Aspire gives them. That domain is only known once the
/// Container Apps environment exists. Calls to it don't leave the environment.
/// </summary>
internal static partial class AcaPublicAddress
{
    /// <summary>What comes between the app's name and the environment's domain; null when the app is called by its name alone.</summary>
    public static string? Infix(AspireManifest manifest, string service, AcaTargetConfig cfg)
    {
        var resource = manifest.Resources[service];
        if (cfg.IngressType != AcaIngressType.External || AcaManifestGenerator.IngressBinding(resource, cfg.IngressType) is not { } ingress ||
            !resource.Bindings![ingress].IsExternal)
        {
            return null;
        }

        var settings = AcaServiceSettings.Combine(AcaServiceSettings.FromManifest(resource), cfg.Services?.GetValueOrDefault(service))
            ?.Resource["properties"]?["configuration"]?["ingress"];
        return Is(settings?["allowInsecure"], true) ? null : Is(settings?["external"], false) ? ".internal." : ".";
    }

    private static bool Is(JsonNode? node, bool value) => node is JsonValue v && v.TryGetValue<bool>(out var set) && set == value;

    /// <summary>Whether anything in the manifest uses the address of an app that needs the environment's domain.</summary>
    public static bool IsUsed(AspireManifest manifest, AcaTargetConfig cfg)
    {
        foreach (Match match in Address().Matches(JsonSerializer.Serialize(manifest)))
        {
            var service = match.Groups["service"].Value;
            if (manifest.Resources.TryGetValue(service, out var resource) && resource.IsDeployable && Infix(manifest, service, cfg) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>{api.bindings.http.url}</c>; not its <c>targetPort</c>, which the app itself listens on.</summary>
    [GeneratedRegex(@"\{(?<service>[A-Za-z0-9_-]+)\.bindings\.[A-Za-z0-9_-]+\.(url|host|port|scheme)\}")]
    private static partial Regex Address();
}
