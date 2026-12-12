using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Fly;

/// <summary>
/// Health-gated rollouts: one app at a time, deployed the way apply deploys it (its Machines
/// replaced with the configured strategy, each waited on until its checks pass). The revision is
/// the hash of the Machine config, which every Machine carries in its metadata, so the health gate
/// checks that each Machine runs it and none failed. To undo an app, its Machines go back to the
/// configs they had before: Machines the rollout updated are updated back, ones it added are
/// destroyed and ones it replaced are started again. Secrets aren't versioned on Fly, so a secret
/// the rollout changed keeps its new value.
/// </summary>
public sealed partial class FlyDeploymentTarget : IRolloutTarget
{
    /// <summary>The revision a database's rollout reports: databases don't deploy, so there is nothing to watch.</summary>
    private const string DatabaseRevision = "database:";

    /// <summary>Snapshot data key prefix: one entry per Machine, its region and config (no secrets: those are app secrets).</summary>
    private const string MachineData = "machine:";

    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var (app, _) = await api.FindAppAsync(cfg.NameOf(service), ct);
        if (app is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var machines = await OwnMachinesAsync(api, app.Name, ct);
        var snapshot = new ServiceSnapshot { ServiceName = service, Existed = true, Revision = Revision(machines) };
        foreach (var machine in machines.Where(m => m.Config is not null))
        {
            snapshot.Data[MachineData + machine.Id] = new JsonObject
            {
                ["region"] = machine.Region,
                ["config"] = machine.Config!.DeepClone()
            }.ToJsonString();
        }

        return snapshot;
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var token = cfg.ReadToken(GetVariable);
        if (token is null)
        {
            return Failed(service, MissingToken(cfg));
        }

        var api = Client(token);
        try
        {
            var fly = await GenerateCheckedAsync(manifest, config, null, ct);
            await FlyGenerator.WriteAsync(fly, outputDirectory, ct);
            var live = await LoadLiveAsync(api, cfg, fly, ct);
            await CheckOwnershipAsync(api, cfg, fly, live, ct);

            var connections = await EnsureDatabasesAsync(api, cfg, fly, live, ct);
            if (fly.Databases.Any(d => d.Resource == service))
            {
                return new AppliedRevision { ServiceName = service, Success = true, Revision = DatabaseRevision + service };
            }

            fly = await GenerateCheckedAsync(manifest, config, new FlyKnownState { Connections = connections }, ct, quiet: true);
            if (fly.Apps.FirstOrDefault(a => a.Resource == service) is not { } desired)
            {
                return Failed(service, $"{service} isn't deployed to Fly.");
            }

            var result = await ApplyAppAsync(api, cfg, desired, live.Apps.GetValueOrDefault(desired.Name),
                new FlyImages(Processes, token, logger), ct);
            await AttachDatabasesAsync(api, fly, live, ct);
            return result.Success
                ? new AppliedRevision { ServiceName = service, Success = true, Revision = desired.ConfigHash }
                : Failed(service, result.Error ?? "the deploy failed");
        }
        catch (Exception ex) when (ex is FlyApiException or InvalidOperationException or TimeoutException)
        {
            return Failed(service, ex.Message);
        }
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        if (revision.StartsWith(DatabaseRevision, StringComparison.Ordinal))
        {
            return HealthObservation.Healthy("database ready");
        }

        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var name = cfg.NameOf(service);
        var machines = await OwnMachinesAsync(api, name, ct);
        if (machines.Count == 0)
        {
            return HealthObservation.Failed($"'{name}' has no Machines.");
        }

        if (machines.FirstOrDefault(m => m.State == "failed") is { } failed)
        {
            return HealthObservation.Failed($"Machine {failed.Id} ({failed.Region}) failed (deployify logs {service}).");
        }

        var behind = machines.Where(m => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != revision).ToList();
        if (behind.Count > 0)
        {
            return HealthObservation.Failed(
                $"{behind.Count} of {machines.Count} Machine(s) of '{name}' don't run this deploy's config ({string.Join(", ", behind.Select(m => m.Id))}).");
        }

        // Fly Proxy may have stopped or suspended an idle Machine; it starts again on the next request.
        if (machines.FirstOrDefault(m => m.State is not ("started" or "stopped" or "suspended")) is { } settling)
        {
            return HealthObservation.Progressing($"Machine {settling.Id} is {settling.State}");
        }

        var failing = machines.SelectMany(m => m.Checks.Where(c => c.Status is not "passing").Select(c => (m, c))).FirstOrDefault();
        return failing.c is { } check && failing.m.State == "started"
            ? HealthObservation.Progressing($"Machine {failing.m.Id}: check {check.Name} is {check.Status}")
            : HealthObservation.Healthy($"{machines.Count} Machine(s) on config {revision}");
    }

    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        var api = Api(cfg);
        var name = cfg.NameOf(snapshot.ServiceName);
        var (app, _) = await api.FindAppAsync(name, ct);
        if (app is null)
        {
            return null; // a database, or an app that is gone already
        }

        if (!snapshot.Existed)
        {
            // A new app: take it away again, as prune would. Its databases stay.
            await DeleteServiceAsync(config, snapshot.ServiceName, new DeleteOptions(), ct);
            return null;
        }

        var before = snapshot.Data
            .Where(kv => kv.Key.StartsWith(MachineData, StringComparison.Ordinal))
            .Select(kv => (Id: kv.Key[MachineData.Length..], Node: JsonNode.Parse(kv.Value)!.AsObject()))
            .ToList();
        var now = (await OwnMachinesAsync(api, name, ct)).ToDictionary(m => m.Id, StringComparer.Ordinal);

        foreach (var (id, node) in before)
        {
            var config2 = node["config"]!.AsObject();
            var hash = FlyApi.Str(config2["metadata"]?[DesiredApp.ConfigKey]);
            if (now.TryGetValue(id, out var machine))
            {
                if (machine.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != hash || machine.State == "failed")
                {
                    await api.UpdateMachineAsync(name, id, new JsonObject { ["config"] = config2.DeepClone() }, ct);
                    logger.LogInformation("{Name}: put Machine {Id} back on its previous config.", name, id);
                }

                now.Remove(id);
                continue;
            }

            // Replaced (blue-green) or removed: start one like it. A volume a gone Machine had is free again.
            var body = new JsonObject { ["region"] = node["region"]!.DeepClone(), ["config"] = config2.DeepClone() };
            var created = await api.CreateMachineAsync(name, body, ct);
            logger.LogInformation("{Name}: started Machine {Id} ({Region}) on the previous config, for {Old}.",
                name, created.Id, created.Region, id);
        }

        // What the rollout added.
        foreach (var extra in now.Values)
        {
            await api.DestroyMachineAsync(name, extra.Id, ct);
            logger.LogInformation("{Name}: destroyed Machine {Id}, which the rollout added.", name, extra.Id);
        }

        return snapshot.Revision;
    }

    /// <summary>False: a failed deploy puts back what it changed itself, and the gate reports what is left.</summary>
    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default) => Task.FromResult(false);

    public Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = FlyTargetConfig.From(config);
        return Task.FromResult(cfg.ReadToken(GetVariable) is null ? MissingToken(cfg) : null);
    }

    /// <summary>The config hash all the Machines run, or null when they run different ones (or there are none).</summary>
    private static string? Revision(IReadOnlyList<FlyMachine> machines)
    {
        var hashes = machines.Select(m => m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey)).Distinct().ToList();
        return hashes is [{ } hash] ? hash : null;
    }

    private static AppliedRevision Failed(string service, string error)
        => new() { ServiceName = service, Success = false, Error = error };
}
