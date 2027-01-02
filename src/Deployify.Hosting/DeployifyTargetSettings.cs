using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Target.AzureContainerApps;
using Deployify.Target.Compose;
using Deployify.Target.Kubernetes;

namespace Deployify.Hosting;

/// <summary>A callback from <c>WithDeployifyContainerApp</c>.</summary>
internal sealed record DeployifyContainerAppAnnotation(Action<AcaServiceSettings> Configure) : IResourceAnnotation;

/// <summary>A callback from <c>WithDeployifyKubernetes</c>.</summary>
internal sealed record DeployifyKubernetesAnnotation(Action<KubernetesServiceSettings> Configure) : IResourceAnnotation;

/// <summary>A callback from <c>WithDeployifyCompose</c>.</summary>
internal sealed record DeployifyComposeAnnotation(Action<ComposeServiceSettings> Configure) : IResourceAnnotation;

/// <summary>The cron expression of <c>WithDeployifySchedule</c>.</summary>
internal sealed record DeployifyScheduleAnnotation(string Cron) : IResourceAnnotation;

/// <summary>
/// Writes what Aspire's manifest leaves out about single resources into the Deployify resource's manifest entry:
/// their health probes (<c>WithHttpProbe</c>), their replicas (<c>WithReplicas</c>), how they export telemetry (<c>WithOtlpExporter</c>), their files (<c>WithContainerFiles</c>), their schedule and their settings for a target. That way they also reach
/// Deployify's own CLI, which only sees the manifest.
/// </summary>
internal static class DeployifyTargetSettings
{
    /// <summary>What <c>PublishAsDockerComposeService</c>, of <c>Aspire.Hosting.Docker</c>, puts on a resource. Handled as the one below.</summary>
    private const string ComposeCustomization = "Aspire.Hosting.Docker.DockerComposeServiceCustomizationAnnotation";

    /// <summary>
    /// What Aspire's <c>PublishAsKubernetesService</c> puts on a resource: a callback Deployify can't apply, but warns
    /// about. By name, so an AppHost without <c>Aspire.Hosting.Kubernetes</c> doesn't get that package from Deployify.
    /// </summary>
    private const string KubernetesCustomization = "Aspire.Hosting.Kubernetes.KubernetesServiceCustomizationAnnotation";

    public static void Write(ManifestPublishingContext context, IEnumerable<IResource> resources, JsonObject containerFiles)
    {
        var probes = new JsonObject();
        var replicas = new JsonObject();
        var otlp = new JsonObject();
        var containerApps = new JsonObject();
        var kubernetes = new JsonObject();
        var compose = new JsonObject();
        var schedules = new JsonObject();
        var customizations = new JsonObject();
        foreach (var resource in resources.OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            var own = resource.Annotations.OfType<EndpointProbeAnnotation>().Select(Probe).ToList();
            if (own.Count > 0)
            {
                probes[resource.Name] = JsonSerializer.SerializeToNode(own, ResourceProbe.JsonOptions);
            }

            if (resource.Annotations.OfType<ReplicaAnnotation>().LastOrDefault() is { } count)
            {
                replicas[resource.Name] = count.Replicas;
            }

            if (resource.Annotations.OfType<OtlpExporterAnnotation>().LastOrDefault() is { } exporter)
            {
                otlp[resource.Name] = exporter.RequiredProtocol is OtlpProtocol.HttpProtobuf or OtlpProtocol.HttpJson
                    ? DashboardTelemetry.Http
                    : DashboardTelemetry.Grpc;
            }

            if (resource.Annotations.OfType<DeployifyScheduleAnnotation>().LastOrDefault() is { } schedule)
            {
                schedules[resource.Name] = schedule.Cron;
            }

            var callbacks = resource.Annotations.OfType<DeployifyContainerAppAnnotation>().ToList();
            if (callbacks.Count > 0)
            {
                var settings = new AcaServiceSettings();
                foreach (var callback in callbacks)
                {
                    callback.Configure(settings);
                }

                containerApps[resource.Name] = settings.ToManifest();
            }

            var kubernetesCallbacks = resource.Annotations.OfType<DeployifyKubernetesAnnotation>().ToList();
            if (kubernetesCallbacks.Count > 0)
            {
                var settings = new KubernetesServiceSettings();
                foreach (var callback in kubernetesCallbacks)
                {
                    callback.Configure(settings);
                }

                kubernetes[resource.Name] = settings.ToManifest();
            }

            var composeCallbacks = resource.Annotations.OfType<DeployifyComposeAnnotation>().ToList();
            if (composeCallbacks.Count > 0)
            {
                var settings = new ComposeServiceSettings();
                foreach (var callback in composeCallbacks)
                {
                    callback.Configure(settings);
                }

                compose[resource.Name] = settings.ToManifest();
            }

            var customized = new JsonArray();
            foreach (var (annotation, method) in new[]
                     {
                         (KubernetesCustomization, AspireCustomizations.Kubernetes), (ComposeCustomization, AspireCustomizations.Compose)
                     })
            {
                if (resource.Annotations.Any(a => a.GetType().FullName == annotation))
                {
                    customized.Add(method);
                }
            }

            if (customized.Count > 0)
            {
                customizations[resource.Name] = customized;
            }
        }

        var all = new JsonObject();
        if (probes.Count > 0)
        {
            all[ResourceProbe.ManifestKey] = probes;
        }

        if (replicas.Count > 0)
        {
            all[ResourceReplicas.ManifestKey] = replicas;
        }

        if (otlp.Count > 0)
        {
            all[DashboardTelemetry.ManifestKey] = otlp;
        }

        if (schedules.Count > 0)
        {
            all[JobAnnotations.ScheduleSetting] = schedules;
        }

        if (containerApps.Count > 0)
        {
            all[AcaServiceSettings.ManifestKey] = containerApps;
        }

        if (kubernetes.Count > 0)
        {
            all[KubernetesServiceSettings.ManifestKey] = kubernetes;
        }

        if (compose.Count > 0)
        {
            all[ComposeServiceSettings.ManifestKey] = compose;
        }

        if (customizations.Count > 0)
        {
            all[AspireCustomizations.ManifestKey] = customizations;
        }

        if (containerFiles.Count > 0)
        {
            all[ContainerFiles.ManifestKey] = containerFiles;
        }

        if (all.Count > 0)
        {
            context.Writer.WritePropertyName("settings");
            all.WriteTo(context.Writer);
        }
    }

    private static ResourceProbe Probe(EndpointProbeAnnotation probe) => new(
        probe.Type switch
        {
            ProbeType.Startup => ResourceProbe.Startup,
            ProbeType.Readiness => ResourceProbe.Readiness,
            _ => ResourceProbe.Liveness
        },
        probe.EndpointReference.EndpointName, probe.Path)
    {
        InitialDelaySeconds = probe.InitialDelaySeconds,
        PeriodSeconds = probe.PeriodSeconds,
        TimeoutSeconds = probe.TimeoutSeconds,
        FailureThreshold = probe.FailureThreshold,
        SuccessThreshold = probe.SuccessThreshold
    };
}
