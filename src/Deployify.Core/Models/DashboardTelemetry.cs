using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Deployify.Core.Models;

/// <summary>
/// Points the services at the Aspire Dashboard that <see cref="EnvironmentConfig.DeployDashboard"/> adds, so that
/// their telemetry shows up in it.
/// </summary>
public static class DashboardTelemetry
{
    /// <summary>The name of the OTLP protocols in the manifest entry's <c>settings</c> (see <see cref="TargetSettings"/>).</summary>
    public const string ManifestKey = "otlp";

    /// <summary>The value for a resource that exports over gRPC, which is what the dashboard's endpoint speaks.</summary>
    public const string Grpc = "grpc";

    /// <summary>The value for a resource the AppHost makes export over HTTP (<c>WithOtlpExporter(OtlpProtocol.HttpProtobuf)</c>).</summary>
    public const string Http = "http";

    public const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string ProtocolVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";
    public const string ServiceNameVariable = "OTEL_SERVICE_NAME";

    /// <summary>
    /// The targets where a service can reach the dashboard's OTLP port without depending on the dashboard to run.
    /// Not on Nomad: a task there waits for the address of a service it refers to, and restarts when it moves.
    /// Not on ECS, where Service Connect serves only a service's first port. Cloud Run serves one HTTP port, and
    /// the host target and IIS don't run containers.
    /// </summary>
    private static readonly HashSet<DeploymentTargetType> s_targets =
    [
        DeploymentTargetType.Compose, DeploymentTargetType.Kubernetes, DeploymentTargetType.Helm, DeploymentTargetType.ArgoCd,
        DeploymentTargetType.Flux, DeploymentTargetType.OvhCloud, DeploymentTargetType.OpenShift,
        DeploymentTargetType.NomadConsul, DeploymentTargetType.AzureContainerApps
    ];

    /// <summary>
    /// Returns the manifest with the OTLP variables set on every service that exports telemetry: projects, and what
    /// the AppHost calls <c>WithOtlpExporter</c> on (which takes <c>AddDeployify()</c>, as Aspire's manifest leaves it out).
    /// A service whose endpoint is set already, in the AppHost or in the environment's service overrides, keeps its own.
    /// Run after <see cref="TargetSettings.WithTargetSettings"/>, and before
    /// <see cref="AspireManifestExtensions.WithInferredReferences"/>, which finds the reference to the dashboard.
    /// </summary>
    public static AspireManifest WithDashboardTelemetry(this AspireManifest manifest, EnvironmentConfig config)
    {
        if (!config.DeployDashboard || !s_targets.Contains(config.Target) ||
            !manifest.Resources.TryGetValue(AspireDashboard.ResourceName, out var dashboard) ||
            dashboard.Bindings?.ContainsKey(AspireDashboard.OtlpBinding) != true)
        {
            return manifest;
        }

        var resources = new Dictionary<string, AspireResource>(manifest.Resources);
        foreach (var (name, resource) in manifest.Resources.Where(r => r.Key != AspireDashboard.ResourceName))
        {
            if (!resource.IsDeployable || Protocol(resource) != Grpc ||
                resource.Env?.ContainsKey(EndpointVariable) == true ||
                config.ServiceOverrides.GetValueOrDefault(name)?.Env.ContainsKey(EndpointVariable) == true)
            {
                continue;
            }

            const string binding = $"{AspireDashboard.ResourceName}.bindings.{AspireDashboard.OtlpBinding}";
            var copy = resource.Copy();
            copy.Env = new Dictionary<string, string>(resource.Env ?? [])
            {
                // Not the binding's url: OTLP over gRPC takes an http:// address.
                [EndpointVariable] = $"http://{{{binding}.host}}:{{{binding}.port}}",
                [ProtocolVariable] = Grpc
            };
            copy.Env.TryAdd(ServiceNameVariable, name);
            resources[name] = copy;
        }

        return new AspireManifest { Resources = resources, ExtensionData = manifest.ExtensionData };
    }

    /// <summary>The protocol the resource exports telemetry with, or null when it doesn't, as far as the manifest says.</summary>
    private static string? Protocol(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<string>(json)
            : resource.IsProject ? Grpc : null;
}
