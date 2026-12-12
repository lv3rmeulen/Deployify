using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Radius;

/// <summary>
/// Health-gated rollouts: one container at a time, each a <c>rad deploy</c> of a Bicep file with
/// only that container in it (and the gateway with the routes of the containers that exist), so
/// the others aren't touched. The revision is the container's image, and the health gate reads
/// its provisioning state with <c>rad resource show</c>. Radius keeps no history, so the snapshot
/// is the container as <c>rad resource show</c> printed it, and a rollback deploys that again.
/// Secret values live in secret stores, which a rollback leaves as the rollout set them.
/// </summary>
public sealed partial class RadiusDeploymentTarget : IRolloutTarget
{
    /// <summary>Snapshot data: the container's properties before the rollout, as JSON.</summary>
    private const string PropertiesData = "properties";

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var resource = await Cli(cfg).ShowContainerAsync(Names.Resource(service), ct);
        if (resource?["properties"] is not JsonObject properties)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var snapshot = new ServiceSnapshot { ServiceName = service, Existed = true, Revision = Image(properties) };
        snapshot.Data[PropertiesData] = properties.ToJsonString();
        return snapshot;
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        try
        {
            var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
            if (app.Containers.FirstOrDefault(c => c.Resource == service) is not { } container)
            {
                return Failed(service, $"{service} isn't deployed to Radius.");
            }

            var deployed = await Cli(cfg).ListContainersAsync(ct);
            var only = app.WithOnly(container.Name, deployed);
            var files = await RadiusAppGenerator.WriteAsync(only, cfg, Path.Combine(outputDirectory, "rollout", container.Name), ct);
            var error = await DeployAsync(only, cfg, Path.GetFullPath(files[0]), ct);
            return error is null
                ? new AppliedRevision { ServiceName = service, Success = true, Revision = container.Image ?? "" }
                : Failed(service, error);
        }
        catch (InvalidOperationException ex)
        {
            return Failed(service, ex.Message);
        }
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var name = Names.Resource(service);
        if ((await Cli(cfg).ShowContainerAsync(name, ct))?["properties"] is not JsonObject properties)
        {
            return HealthObservation.Failed($"container '{name}' isn't in application '{cfg.EffectiveApplicationName}'.");
        }

        var state = properties["provisioningState"]?.GetValue<string>() ?? "Unknown";
        if (state is "Failed" or "Canceled")
        {
            return HealthObservation.Failed($"container '{name}' is {state} (deployify logs {service}).");
        }

        if (state != "Succeeded")
        {
            return HealthObservation.Progressing($"container '{name}' is {state}");
        }

        return Image(properties) == revision
            ? HealthObservation.Healthy($"container '{name}' runs {revision}")
            : HealthObservation.Failed($"container '{name}' runs {Image(properties) ?? "no image"}, not {revision}.");
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        if (!snapshot.Existed)
        {
            // A new container: remove it, with its secret store, as prune would.
            await DeleteServiceAsync(config, snapshot.ServiceName, new DeleteOptions(), ct);
            return null;
        }

        if (!snapshot.Data.TryGetValue(PropertiesData, out var json) || JsonNode.Parse(json) is not JsonObject properties)
        {
            return null;
        }

        var name = Names.Resource(snapshot.ServiceName);
        var app = RadiusAppGenerator.Shell(cfg);
        var directory = Path.Combine(Path.GetTempPath(), "deployify-radius-rollback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var bicep = Path.Combine(directory, app.FileName);
            await File.WriteAllTextAsync(bicep, app.RestoreBicep(name, properties), new UTF8Encoding(false), ct);
            await RadiusAppGenerator.WriteBicepConfigAsync(directory, ct);
            if (await DeployAsync(app, cfg, bicep, ct) is { } error)
            {
                throw new InvalidOperationException($"Couldn't put container '{name}' back: {error}");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        logger.LogInformation("Put container '{Name}' back as it was before the rollout.", name);
        return snapshot.Revision;
    }

    /// <summary>False: Radius keeps no earlier version to go back to.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        return await processes.IsAvailableAsync(cfg.RadPath, ["version"], ct: ct)
            ? null
            : RadCli.NotInstalled(cfg.RadPath);
    }

    private static string? Image(JsonObject properties) => properties["container"]?["image"]?.GetValue<string>();

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
