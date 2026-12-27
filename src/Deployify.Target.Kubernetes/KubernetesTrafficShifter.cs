using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Target.Kubernetes.Manifests;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

/// <summary>
/// Canary and blue-green rollouts on Kubernetes without a service mesh, shared by the Kubernetes,
/// OVHcloud and Helm targets. The service's own Deployment is left alone until promotion:
/// <list type="bullet">
/// <item>Canary: a second Deployment <c>{service}-canary</c> with the same <c>app</c> label, so the
/// service's Service spreads requests over both. Its share follows from the number of pods
/// (<see cref="TrafficPrecision.Instances"/>): N stable pods and c canary pods give it c / (N + c).</item>
/// <item>Blue-green: a full-size Deployment <c>{service}-preview</c> with its own <c>app</c> label and a
/// <c>{service}-preview</c> Service to try it at, then the switch: the service's Service selector
/// is pointed at the preview pods.</item>
/// </list>
/// Promotion applies the generated manifests, so the service ends up exactly as a plain apply
/// leaves it; the candidate's objects are then deleted. The candidate reads copies of the new
/// ConfigMap and secrets, so the running pods keep their values until promotion.
/// </summary>
internal sealed class KubernetesTrafficShifter(ILogger logger)
{
    public static string CanaryName(string service) => $"{service}-canary";

    public static string PreviewName(string service) => $"{service}-preview";

    public static string CandidateConfigName(string service) => $"{service}-config-candidate";

    /// <summary>The candidate's copy of the service's Secret, holding the new values.</summary>
    public static string CandidateSecretName(string service) => $"{service}-secrets-candidate";

    public static bool IsPreview(string service, string candidate) => candidate == PreviewName(service);

    /// <summary>
    /// Starts the candidate, after the caller removed any earlier one and put its secrets in place:
    /// <paramref name="candidateSecret"/> is the Secret holding them, which the candidate refers to
    /// instead of the service's own, or null when it reads them some other way.
    /// </summary>
    public async Task<AppliedRevision> StartAsync(
        KubectlRunner kubectl, KubernetesServiceManifest svc, RolloutStrategy strategy, string? candidateSecret, CancellationToken ct)
    {
        var service = svc.ServiceName;
        var ns = svc.Namespace;
        var live = await kubectl.GetDeploymentJsonAsync(service, ns, ct)
                   ?? throw new InvalidOperationException($"Deployment {ns}/{service} doesn't exist, so there is nothing to run a candidate next to.");
        var stable = Math.Max(1, KubernetesDeploymentStatus.Parse(live).SpecReplicas);
        var preview = strategy.Kind == RolloutStrategyKind.BlueGreen;
        var name = preview ? PreviewName(service) : CanaryName(service);
        var weighted = !preview && UsesRouteWeights(svc);

        var files = KubernetesManifestBuilder.Build(svc);
        string? configName = null;
        if (files.FirstOrDefault(f => f.FileName == "configmap.yaml").Model is { } configMap)
        {
            configName = CandidateConfigName(service);
            await kubectl.ApplyTextAsync(
                CandidateManifests.ConfigMap(KubernetesManifestBuilder.ToText(configMap), service, configName), ct);
        }

        var deployment = files.First(f => f.FileName == "deployment.yaml").Model;
        // A Route-weighted canary, like a preview, has pods of its own (app: {name}), out of the service's Service.
        await kubectl.ApplyTextAsync(CandidateManifests.Deployment(
            KubernetesManifestBuilder.ToText(deployment), service, name, preview || weighted,
            preview ? stable : 1, configName, $"{service}-config", candidateSecret, KubernetesManifestGenerator.SecretName(svc)), ct);

        if (weighted && files.FirstOrDefault(f => f.FileName == "service.yaml").Model is { } canaryService)
        {
            // Its own Service, then the Route's second backend, with no traffic yet.
            await kubectl.ApplyTextAsync(
                CandidateManifests.PreviewService(KubernetesManifestBuilder.ToText(canaryService), service, name), ct);
            await kubectl.PatchAsync("route", ns, service, RouteWeightsPatch(name, 0), ct);
            logger.LogInformation("Route {Namespace}/{Name} now also leads to {Canary}, with no traffic yet (routes.canaryWeights).",
                ns, service, name);
        }

        string? url = null;
        if (preview && files.FirstOrDefault(f => f.FileName == "service.yaml").Model is { } serviceModel)
        {
            await kubectl.ApplyTextAsync(
                CandidateManifests.PreviewService(KubernetesManifestBuilder.ToText(serviceModel), service, name), ct);
            var port = svc.Ports.FirstOrDefault(p => p.IsHttp) ?? svc.Ports.FirstOrDefault();
            url = $"http://{name}.{ns}.svc.cluster.local" + (port is null ? "" : $":{port.ContainerPort}");
        }

        logger.LogInformation("Started {Kind} {Namespace}/{Name} next to {Service}.",
            preview ? "preview" : "canary", ns, name, service);
        return new AppliedRevision { ServiceName = service, Success = true, Revision = name, PreviewUrl = url };
    }

    /// <summary>The candidate Deployment's rollout, judged at its latest generation (scaling it bumps the generation).</summary>
    public static async Task<HealthObservation> ObserveAsync(KubectlRunner kubectl, string ns, string candidate, CancellationToken ct)
    {
        var json = await kubectl.GetDeploymentJsonAsync(candidate, ns, ct);
        if (json is null)
        {
            return HealthObservation.Failed($"the candidate deployment {ns}/{candidate} is gone");
        }

        var status = KubernetesDeploymentStatus.Parse(json);
        return KubernetesRolloutHealth.Evaluate(status, status.Generation);
    }

    /// <summary>
    /// Canary: scales the canary so it has about <paramref name="percent"/> of the pods. Blue-green at
    /// 100%: switches the Service to the preview's pods. Returns the share the candidate gets.
    /// </summary>
    public async Task<int> ShiftAsync(
        KubectlRunner kubectl, string ns, string service, string candidate, int percent, CancellationToken ct)
    {
        if (IsPreview(service, candidate))
        {
            if (percent < 100)
            {
                return 0; // a preview gets no traffic before the switch
            }

            if (await kubectl.GetJsonAsync("service", ns, service, ct) is not null)
            {
                await kubectl.PatchAsync("service", ns, service, SelectorPatch(candidate), ct);
                logger.LogInformation("Switched Service {Namespace}/{Name} to {Candidate}.", ns, service, candidate);
            }

            return 100;
        }

        var live = await kubectl.GetDeploymentJsonAsync(service, ns, ct)
                   ?? throw new InvalidOperationException($"Deployment {ns}/{service} disappeared during the canary.");
        var stable = Math.Max(1, KubernetesDeploymentStatus.Parse(live).SpecReplicas);

        // A canary with a Service of its own is Route-weighted (see StartAsync): the Route sets its share
        // exactly, and it gets about as many pods as its share of the load needs.
        if (await kubectl.GetJsonAsync("service", ns, candidate, ct) is not null)
        {
            await kubectl.ScaleDeploymentAsync(candidate, ns, WeightedCanaryReplicas(stable, percent), ct);
            await kubectl.PatchAsync("route", ns, service, RouteWeightsPatch(candidate, percent), ct);
            return percent;
        }

        var (canary, share) = CanaryReplicas(stable, percent);
        await kubectl.ScaleDeploymentAsync(candidate, ns, canary, ct);
        return share;
    }

    /// <summary>
    /// Whether a canary of <paramref name="svc"/> is Route-weighted: routes.canaryWeights is on and the
    /// service has a Route that isn't <c>reencrypt</c>. A reencrypt Route checks the certificate of each
    /// Service it leads to against that Service's name, and the canary's pods only have the service's.
    /// </summary>
    private bool UsesRouteWeights(KubernetesServiceManifest svc)
    {
        if (!svc.HasRoute || !svc.RouteCanaryWeights)
        {
            return false;
        }

        if (svc.RouteTermination == "reencrypt")
        {
            logger.LogWarning(
                "{Name} has a reencrypt Route, which routes.canaryWeights doesn't cover: its canary's share follows the number of pods.",
                svc.ServiceName);
            return false;
        }

        return true;
    }

    /// <summary>Pods for a Route-weighted canary at <paramref name="percent"/>: that share of the running pods, at least one.</summary>
    internal static int WeightedCanaryReplicas(int stable, int percent)
        => Math.Max(1, (int)Math.Ceiling(stable * Math.Clamp(percent, 0, 100) / 100.0 - 1e-9));

    /// <summary>
    /// A merge patch giving the Route's own Service 100 - <paramref name="percent"/> and the canary's
    /// Service <paramref name="percent"/> of its requests.
    /// </summary>
    internal static string RouteWeightsPatch(string canary, int percent) => JsonSerializer.Serialize(new
    {
        spec = new
        {
            to = new { weight = 100 - percent },
            alternateBackends = new[] { new { kind = "Service", name = canary, weight = percent } }
        }
    });

    /// <summary>A merge patch sending all of the Route's requests to its own Service again, as generated.</summary>
    internal const string RouteResetPatch = """{"spec":{"to":{"weight":null},"alternateBackends":null}}""";

    /// <summary>
    /// Canary pods for <paramref name="percent"/> of the traffic next to <paramref name="stable"/>
    /// pods, and the share that gives: c / (stable + c), with c at least 1.
    /// </summary>
    internal static (int Replicas, int Share) CanaryReplicas(int stable, int percent)
    {
        var canary = percent >= 100
            ? stable
            : Math.Max(1, (int)Math.Ceiling(stable * percent / (double)(100 - percent) - 1e-9));
        return (canary, (int)Math.Round(100.0 * canary / (stable + canary), MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// After promotion: points the Service back at the service's own pods (now on the new
    /// version) and deletes the candidate's objects.
    /// </summary>
    public async Task FinishAsync(KubectlRunner kubectl, string ns, string service, CancellationToken ct)
    {
        await RemoveCandidatesAsync(kubectl, ns, service, ct);
        logger.LogInformation("Removed the candidate of {Namespace}/{Name}.", ns, service);
    }

    /// <summary>
    /// Sends all traffic back to the service's own pods and deletes any candidate. Safe to call
    /// when there is none; used before a restore and before starting a new candidate.
    /// </summary>
    public static async Task RemoveCandidatesAsync(KubectlRunner kubectl, string ns, string service, CancellationToken ct)
    {
        if (await kubectl.GetJsonAsync("service", ns, service, ct) is { } json && SelectorApp(json) is { } app && app != service)
        {
            await kubectl.PatchAsync("service", ns, service, SelectorPatch(service), ct);
        }

        // A Route-weighted canary (it has a Service of its own): the Route goes back to the service's own
        // Service before the canary goes, so no request is sent to a backend being deleted. Neither a
        // promotion's apply nor helm upgrade takes alternateBackends away, as they never generated it.
        if (await kubectl.GetJsonAsync("service", ns, CanaryName(service), ct) is not null &&
            await kubectl.GetJsonAsync("route", ns, service, ct) is not null)
        {
            await kubectl.PatchAsync("route", ns, service, RouteResetPatch, ct);
        }

        await kubectl.DeleteAsync("service", ns, CanaryName(service), ct);
        await kubectl.DeleteAsync("deployment", ns, CanaryName(service), ct);
        await kubectl.DeleteAsync("deployment", ns, PreviewName(service), ct);
        await kubectl.DeleteAsync("service", ns, PreviewName(service), ct);
        await kubectl.DeleteAsync("configmap", ns, CandidateConfigName(service), ct);
        await kubectl.DeleteAsync("secret", ns, CandidateSecretName(service), ct);
    }

    internal static string SelectorPatch(string app)
        => JsonSerializer.Serialize(new { spec = new { selector = new { app } } });

    internal static string? SelectorApp(string serviceJson)
    {
        using var doc = JsonDocument.Parse(serviceJson);
        return doc.RootElement.TryGetProperty("spec", out var spec) &&
               spec.TryGetProperty("selector", out var selector) && selector.ValueKind == JsonValueKind.Object &&
               selector.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String
            ? app.GetString()
            : null;
    }
}
