using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Fly;

// Replacing an app's Machines: what fly deploy does client-side, done here over the Machines API.
public sealed partial class FlyDeploymentTarget
{
    /// <summary>
    /// Brings the app's Machines to the desired count, regions and config with the configured
    /// strategy, waiting for each new or updated Machine to become healthy. Returns why it failed,
    /// or null. A failed rolling update puts the Machines it already updated back on their old
    /// config; a failed blue-green or canary removes the new Machines.
    /// </summary>
    private async Task<string?> UpdateMachinesAsync(
        IFlyApi api, FlyTargetConfig cfg, DesiredApp app, IReadOnlyList<FlyMachine> machines, List<FlyVolume> volumes,
        ulong? secretsVersion, DateTimeOffset deadline, CancellationToken ct)
    {
        await RemoveLeftoversAsync(api, app, ct);

        var force = secretsVersion is not null;
        bool Stale(FlyMachine m) => force || m.Metadata.GetValueOrDefault(DesiredApp.ConfigKey) != app.ConfigHash;

        // A Machine can't gain or lose its volume by an update: such Machines are replaced.
        bool MustReplace(FlyMachine m) => (app.Volume is null) != (m.MountedVolume is null);

        var keep = new List<FlyMachine>();
        var extras = new List<FlyMachine>();
        var missing = new List<string>();
        foreach (var (region, count) in app.MachinesPerRegion)
        {
            var inRegion = machines.Where(m => m.Region == region && !MustReplace(m)).OrderBy(m => Stale(m) ? 1 : 0).ToList();
            keep.AddRange(inRegion.Take(count));
            extras.AddRange(inRegion.Skip(count));
            missing.AddRange(Enumerable.Repeat(region, Math.Max(0, count - inRegion.Count)));
        }

        extras.AddRange(machines.Where(m => !app.MachinesPerRegion.ContainsKey(m.Region) || MustReplace(m)));
        var stale = keep.Where(Stale).ToList();

        var strategy = cfg.Strategy;
        if (strategy is FlyUpdateStrategy.Canary or FlyUpdateStrategy.BlueGreen && app.Volume is not null)
        {
            strategy = FlyUpdateStrategy.Rolling;
        }

        // The first deploy of an app has nothing to protect: start everything at once.
        if (machines.Count == 0)
        {
            strategy = FlyUpdateStrategy.Immediate;
        }

        logger.LogInformation("{Name}: {Stale} Machine(s) to update, {Missing} to create, {Extra} to remove ({Strategy}).",
            app.Name, stale.Count, missing.Count, extras.Count, strategy);

        var volumePool = new VolumePool(api, app, volumes, logger);
        var error = strategy switch
        {
            FlyUpdateStrategy.Immediate => await ImmediateAsync(api, app, stale, missing, volumePool, secretsVersion, deadline, ct),
            FlyUpdateStrategy.BlueGreen => await BlueGreenAsync(api, app, stale, missing, secretsVersion, deadline, ct),
            FlyUpdateStrategy.Canary => await CanaryAsync(api, app, stale, secretsVersion, deadline, ct)
                                        ?? await RollingAsync(api, app, stale, missing, volumePool, secretsVersion, deadline, ct),
            _ => await RollingAsync(api, app, stale, missing, volumePool, secretsVersion, deadline, ct)
        };
        if (error is not null)
        {
            return error;
        }

        // BlueGreen replaced the stale Machines with new ones; they go now too.
        var remove = strategy == FlyUpdateStrategy.BlueGreen ? extras.Concat(stale) : extras;
        foreach (var machine in remove)
        {
            await api.DestroyMachineAsync(app.Name, machine.Id, ct);
            logger.LogInformation("{Name}: destroyed Machine {Id} ({Region}).", app.Name, machine.Id, machine.Region);
        }

        return null;
    }

    private async Task<string?> ImmediateAsync(
        IFlyApi api, DesiredApp app, List<FlyMachine> stale, List<string> missing, VolumePool volumes, ulong? secretsVersion,
        DateTimeOffset deadline, CancellationToken ct)
    {
        var started = new List<(FlyMachine Machine, bool WasIdle)>();
        foreach (var machine in stale)
        {
            started.Add((await api.UpdateMachineAsync(app.Name, machine.Id, UpdateBody(app, machine, secretsVersion), ct), IsIdle(machine)));
        }

        foreach (var region in missing)
        {
            started.Add((await api.CreateMachineAsync(app.Name, CreateBody(app, region, await volumes.TakeAsync(region, ct), secretsVersion), ct), false));
        }

        foreach (var (machine, wasIdle) in started)
        {
            if (await WaitHealthyAsync(api, app, machine, deadline, ct, wasIdle) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    private async Task<string?> RollingAsync(
        IFlyApi api, DesiredApp app, List<FlyMachine> stale, List<string> missing, VolumePool volumes, ulong? secretsVersion,
        DateTimeOffset deadline, CancellationToken ct)
    {
        // New Machines first, so a scale-up or region change adds capacity before anything restarts.
        foreach (var region in missing)
        {
            var created = await api.CreateMachineAsync(app.Name, CreateBody(app, region, await volumes.TakeAsync(region, ct), secretsVersion), ct);
            if (await WaitHealthyAsync(api, app, created, deadline, ct) is { } error)
            {
                await api.DestroyMachineAsync(app.Name, created.Id, ct);
                return error;
            }
        }

        var updated = new List<FlyMachine>();
        foreach (var machine in stale)
        {
            var result = await api.UpdateMachineAsync(app.Name, machine.Id, UpdateBody(app, machine, secretsVersion), ct);
            updated.Add(machine);
            if (await WaitHealthyAsync(api, app, result, deadline, ct, IsIdle(machine)) is { } error)
            {
                await RevertAsync(api, app, updated, ct);
                return error;
            }

            logger.LogInformation("{Name}: Machine {Id} ({Region}) updated and healthy.", app.Name, machine.Id, machine.Region);
        }

        return null;
    }

    /// <summary>One extra Machine with the new config; once healthy it is destroyed and the rolling update goes ahead.</summary>
    private async Task<string?> CanaryAsync(
        IFlyApi api, DesiredApp app, List<FlyMachine> stale, ulong? secretsVersion, DateTimeOffset deadline, CancellationToken ct)
    {
        if (stale.Count == 0)
        {
            return null;
        }

        var body = new JsonObject { ["region"] = stale[0].Region, ["config"] = app.CanaryConfig() };
        AddSecretsVersion(body, secretsVersion);
        var canary = await api.CreateMachineAsync(app.Name, body, ct);
        logger.LogInformation("{Name}: started canary Machine {Id} in {Region}.", app.Name, canary.Id, canary.Region);
        var error = await WaitHealthyAsync(api, app, canary, deadline, ct);
        await api.DestroyMachineAsync(app.Name, canary.Id, ct);
        return error is null ? null : $"the canary failed, so no Machine was changed: {error}";
    }

    /// <summary>A full set of new Machines next to the old ones; the old ones go only once all new ones are healthy.</summary>
    private async Task<string?> BlueGreenAsync(
        IFlyApi api, DesiredApp app, List<FlyMachine> stale, List<string> missing, ulong? secretsVersion,
        DateTimeOffset deadline, CancellationToken ct)
    {
        var green = new List<FlyMachine>();
        foreach (var region in stale.Select(m => m.Region).Concat(missing))
        {
            green.Add(await api.CreateMachineAsync(app.Name, CreateBody(app, region, null, secretsVersion), ct));
        }

        foreach (var machine in green)
        {
            if (await WaitHealthyAsync(api, app, machine, deadline, ct) is { } error)
            {
                foreach (var created in green)
                {
                    await api.DestroyMachineAsync(app.Name, created.Id, ct);
                }

                return $"a new Machine failed, so the old ones keep serving: {error}";
            }
        }

        logger.LogInformation("{Name}: {Count} new Machine(s) healthy; removing the old ones.", app.Name, green.Count);
        return null;
    }

    /// <summary>Puts updated Machines back on the config they had. Best effort: a failure is logged.</summary>
    private async Task RevertAsync(IFlyApi api, DesiredApp app, IEnumerable<FlyMachine> updated, CancellationToken ct)
    {
        foreach (var machine in updated.Where(m => m.Config is not null))
        {
            try
            {
                await api.UpdateMachineAsync(app.Name, machine.Id, new JsonObject { ["config"] = machine.Config!.DeepClone() }, ct);
                logger.LogWarning("{Name}: put Machine {Id} back on its previous config.", app.Name, machine.Id);
            }
            catch (FlyApiException ex)
            {
                logger.LogError("{Name}: couldn't put Machine {Id} back on its previous config: {Error}", app.Name, machine.Id, ex.Message);
            }
        }
    }

    /// <summary>
    /// Runs the release command in a temporary Machine with the new image and secrets, and waits
    /// for it to exit. Returns why it failed, or null when it exited with 0.
    /// </summary>
    private async Task<string?> RunReleaseCommandAsync(
        IFlyApi api, DesiredApp app, ulong? secretsVersion, DateTimeOffset deadline, CancellationToken ct)
    {
        var body = new JsonObject { ["region"] = app.Regions[0], ["config"] = app.ReleaseConfig() };
        AddSecretsVersion(body, secretsVersion);
        var machine = await api.CreateMachineAsync(app.Name, body, ct);
        logger.LogInformation("{Name}: running release command `{Command}` in Machine {Id}.",
            app.Name, string.Join(' ', app.ReleaseCommand!), machine.Id);
        try
        {
            while (true)
            {
                var current = await api.GetMachineAsync(app.Name, machine.Id, ct);
                if (current is null || current.State is "stopped" or "destroyed" or "failed")
                {
                    if (current is { State: "stopped", LastExitCode: null })
                    {
                        logger.LogWarning("{Name}: the release command's Machine stopped, but Fly didn't report an exit code; " +
                                          "going ahead as if it succeeded.", app.Name);
                        return null;
                    }

                    return current?.LastExitCode switch
                    {
                        0 => null,
                        { } code => $"the release command exited with code {code}, so no Machine was changed " +
                                    $"(deployify logs {app.Resource}).",
                        _ => $"the release command's Machine {machine.Id} ended {current?.State ?? "gone"} without an exit code."
                    };
                }

                if (DateTimeOffset.UtcNow > deadline)
                {
                    return $"the release command was still running after the deploy timeout; Machine {machine.Id} was destroyed.";
                }

                await Task.Delay(PollInterval, ct);
            }
        }
        finally
        {
            await api.DestroyMachineAsync(app.Name, machine.Id, CancellationToken.None);
        }
    }

    /// <summary>
    /// Waits until the Machine runs the version that was just deployed (its new instance) and all
    /// its checks pass. A Machine that Fly Proxy had stopped or suspended for being idle
    /// (<paramref name="wasIdle"/>) may stay that way, as with <c>fly deploy</c>: the proxy starts it
    /// with the new version on the next request. Returns why it won't be healthy, or null.
    /// </summary>
    private async Task<string?> WaitHealthyAsync(
        IFlyApi api, DesiredApp app, FlyMachine deployed, DateTimeOffset deadline, CancellationToken ct, bool wasIdle = false)
    {
        var sawStarted = false;
        var detail = "";
        while (true)
        {
            var machine = await api.GetMachineAsync(app.Name, deployed.Id, ct);
            if (machine is null || machine.IsGone)
            {
                return $"Machine {deployed.Id} was destroyed while Deployify waited for it.";
            }

            var current = deployed.InstanceId.Length == 0 || machine.InstanceId == deployed.InstanceId;
            if (current)
            {
                switch (machine.State)
                {
                    case "stopped" or "suspended" when wasIdle && !sawStarted && machine.LastExitCode is null:
                        return null;
                    case "failed":
                        return $"Machine {machine.Id} ({machine.Region}) failed to start (deployify logs {app.Resource}).";
                    case "stopped" when sawStarted || machine.LastExitCode is not null:
                        return $"Machine {machine.Id} ({machine.Region}) stopped" +
                               (machine.LastExitCode is { } code ? $" with exit code {code}" : "") +
                               $" (deployify logs {app.Resource}).";
                    case "started":
                        sawStarted = true;
                        var expected = app.HealthCheckPath is null ? 0 : 1;
                        var failing = machine.Checks.Where(c => c.Status != "passing").ToList();
                        if (machine.Checks.Count >= expected && failing.Count == 0)
                        {
                            return null;
                        }

                        detail = failing.Count > 0
                            ? $"check {failing[0].Name} is {failing[0].Status}{(failing[0].Output is { Length: > 0 } o ? $": {o.Trim()}" : "")}"
                            : "waiting for its first health check";
                        break;
                }
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                return $"Machine {machine.Id} ({machine.Region}) wasn't healthy within the deploy timeout " +
                       $"({(detail.Length > 0 ? detail : $"state {machine.State}")}).";
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    /// <summary>True for a Machine Fly Proxy stopped or suspended because it was idle.</summary>
    private static bool IsIdle(FlyMachine machine) => machine.State is "stopped" or "suspended";

    /// <summary>Removes canary and release-command Machines a cancelled apply left behind.</summary>
    private async Task RemoveLeftoversAsync(IFlyApi api, DesiredApp app, CancellationToken ct)
    {
        foreach (var leftover in (await api.ListMachinesAsync(app.Name, ct)).Where(m => m.Metadata.ContainsKey(DesiredApp.RoleKey)))
        {
            await api.DestroyMachineAsync(app.Name, leftover.Id, ct);
            logger.LogInformation("{Name}: removed leftover {Role} Machine {Id}.", app.Name, leftover.Metadata[DesiredApp.RoleKey], leftover.Id);
        }
    }

    private static JsonObject CreateBody(DesiredApp app, string region, string? volumeId, ulong? secretsVersion)
    {
        var body = new JsonObject { ["region"] = region, ["config"] = app.MachineConfig(volumeId) };
        AddSecretsVersion(body, secretsVersion);
        return body;
    }

    private static JsonObject UpdateBody(DesiredApp app, FlyMachine machine, ulong? secretsVersion)
    {
        var body = new JsonObject { ["config"] = app.MachineConfig(machine.MountedVolume) };
        AddSecretsVersion(body, secretsVersion);
        return body;
    }

    /// <summary>Makes the Machine wait for the secrets just set, so it never starts with the old ones.</summary>
    private static void AddSecretsVersion(JsonObject body, ulong? secretsVersion)
    {
        if (secretsVersion is { } version)
        {
            body["min_secrets_version"] = version;
        }
    }

    /// <summary>The app's volumes not attached to a Machine, handed out per region, and new ones when there are none.</summary>
    private sealed class VolumePool(IFlyApi api, DesiredApp app, List<FlyVolume> volumes, ILogger logger)
    {
        private readonly HashSet<string> _taken = new(StringComparer.Ordinal);

        public async Task<string?> TakeAsync(string region, CancellationToken ct)
        {
            if (app.Volume is not { } volume)
            {
                return null;
            }

            var free = volumes.FirstOrDefault(v => v.Name == volume.Name && v.Region == region && v.AttachedMachineId is null && !_taken.Contains(v.Id));
            if (free is null)
            {
                free = await api.CreateVolumeAsync(app.Name, volume.Name, region, volume.SizeGB, ct);
                volumes.Add(free);
                logger.LogInformation("{Name}: created volume {Id} ({Size} GB) in {Region}.", app.Name, free.Id, volume.SizeGB, region);
            }

            _taken.Add(free.Id);
            return free.Id;
        }
    }
}
