using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.ServiceLogs;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Compose;

/// <summary>
/// IDeploymentTarget implementation for Docker Compose.
///
/// Output structure:
///   {outputDir}/
///     compose.yml               ← merged file (all services, applied at once)
///     {service}/
///       compose.yml             ← per-service file
///       .env                    ← env vars (if GenerateEnvFile = true)
///
/// Apply strategy:
///   1. Write per-service compose files
///   2. Merge into a single compose.yml
///   3. Ensure shared network + declared volumes exist
///   4. docker compose up -d --remove-orphans
///
/// CLI resolution: "docker compose" (plugin) → "docker-compose" (standalone).
/// </summary>
public sealed partial class ComposeDeploymentTarget(
    IPublisher publisher,
    ILogger<ComposeDeploymentTarget> logger) : IDeploymentTarget, IRolloutTarget, IResourceLifecycle, IServiceLogSource
{
    private readonly ComposeFileGenerator _generator = new(logger);

    /// <summary>Starts docker; replaceable in tests.</summary>
    internal IProcessRunner Processes { get; init; } = ProcessRunner.Default;

    /// <summary>Why no Compose CLI can be used with the environment's container runtime, or null when one can.</summary>
    private async Task<string?> CliProblemAsync(EnvironmentConfig config, CancellationToken ct)
        => (await ComposeRunner.FindCliAsync(Processes, config.ContainerRuntime, ct)).Problem;

    private ComposeRunner Runner(EnvironmentConfig config, ComposeTargetConfig cfg) => new(cfg, logger, Processes, config.ContainerRuntime);

    private static string FirstUpper(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary><c>docker logs</c> of the service's containers in the Compose project.</summary>
    public IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(EnvironmentConfig config, ServiceLogQuery query, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return ComposeLogs.ReadAsync(Runner(config, cfg), cfg.ProjectName, query, ct);
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.Compose;
    public string DisplayName => "Docker Compose";
    public bool SupportsContainerFiles => true;

    // ── Ping ─────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(
        EnvironmentConfig config, CancellationToken ct = default)
    {
        var (cli, problem) = await ComposeRunner.FindCliAsync(Processes, config.ContainerRuntime, ct);
        if (cli is null)
        {
            return (false, FirstUpper(problem!) + ".");
        }

        foreach (var warning in cli.Warnings())
        {
            logger.LogWarning("{Warning}", warning);
        }

        var cfg = GetConfig(config);
        var runner = Runner(config, cfg);
        return await runner.PingAsync(ct);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var paths = new List<string>();

        foreach (var svc in services)
        {
            paths.Add(await _generator.WriteServiceFileAsync(svc, outputDirectory, cfg, ct));
        }

        paths.Add(await _generator.WriteMergedFileAsync(services, outputDirectory, cfg, ct));

        return paths;
    }

    // ── Validate ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var results = new List<ValidationResult>();

        var cliProblem = await CliProblemAsync(config, ct);
        var runner = cliProblem is null ? Runner(config, cfg) : null;

        // Validate each per-service file
        foreach (var svc in services)
        {
            var filePath = await _generator.WriteServiceFileAsync(svc, outputDirectory, cfg, ct);

            if (runner is not null)
            {
                var (ok, output) = await runner.ValidateAsync(filePath, ct);
                results.Add(new ValidationResult
                {
                    ArtifactName = filePath,
                    Errors = ok ? [] : [output]
                });
            }
            else
            {
                // No CLI — just confirm the file was written
                results.Add(new ValidationResult { ArtifactName = filePath, Errors = [] });
            }
        }

        // Also validate the merged file, which apply uses
        var mergedPath = await _generator.WriteMergedFileAsync(services, outputDirectory, cfg, ct);
        if (runner is not null)
        {
            var (ok, output) = await runner.ValidateAsync(mergedPath, ct);
            results.Add(new ValidationResult
            {
                ArtifactName = mergedPath,
                Errors = ok ? [] : [output]
            });
        }
        else
        {
            results.Add(new ValidationResult { ArtifactName = mergedPath, Errors = [] });
            logger.LogWarning("Compose can't check the files: {Problem}.", cliProblem);
        }

        return results;
    }

    // ── Plan ─────────────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        return PlanResult.FromDiff(await CompareWithRunningAsync(config, services, cfg, outputDirectory, ct));
    }

    /// <summary>
    /// Writes the compose files (apply uses them) and compares them with what's running; plan
    /// and diff both use this, so they agree. A service that isn't running is Added. For a
    /// running one, <c>up --dry-run</c> (Compose 2.18+) says whether it would be recreated;
    /// without dry-run support it is Unknown rather than guessed. When the running set can't be
    /// read (no compose CLI, Docker not reachable, no compose.yml) every service is Unknown, with
    /// the reason: reporting them as Added would look like a first deploy.
    /// </summary>
    private async Task<List<DiffEntry>> CompareWithRunningAsync(
        EnvironmentConfig config, IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg, string outputDirectory, CancellationToken ct)
    {
        foreach (var svc in services)
        {
            await _generator.WriteServiceFileAsync(svc, outputDirectory, cfg, ct);
        }

        await _generator.WriteMergedFileAsync(services, outputDirectory, cfg, ct);

        var desired = services.Select(s => s.Name).ToHashSet();
        var mergedPath = Path.Combine(outputDirectory, "compose.yml");
        if (await CliProblemAsync(config, ct) is { } problem)
        {
            return Unknown(desired, problem);
        }

        if (!File.Exists(mergedPath))
        {
            return Unknown(desired, "there is no compose.yml to compare");
        }

        var runner = Runner(config, cfg);
        // Every service with a container in the project, running or not (by Compose's labels, so
        // services no longer in the file are seen too), and the ones that run.
        IReadOnlyList<string> existing;
        IReadOnlyList<string> running;
        try
        {
            existing = await runner.GetProjectServicesAsync(ct, servicesOnly: true);
            running = await runner.GetRunningServicesAsync(mergedPath, ct);
        }
        catch (InvalidOperationException ex)
        {
            return Unknown(desired, $"could not reach Docker: {ex.Message}");
        }

        await CheckVolumeDataAsync(services, cfg, runner, ct);

        // Same profiles as apply, or services in the "prod" profile would be left out.
        var dryRun = await runner.DryRunUpAsync(mergedPath, cfg.GenerateProfiles ? ["prod"] : null, ct);

        // Dapr sidecars run as "<service>-dapr"; they belong to their service.
        bool IsSidecar(string s) => s.EndsWith("-dapr", StringComparison.Ordinal) && desired.Contains(s[..^5]);
        var existingSet = existing.Where(s => !IsSidecar(s)).ToHashSet();
        var runningSet = running.ToHashSet();

        var entries = new List<DiffEntry>();
        foreach (var name in desired)
        {
            if (!existingSet.Contains(name))
            {
                entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Added });
            }
            else if (dryRun.Output is null)
            {
                entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Unknown, Reason = dryRun.Problem });
            }
            else if (WouldRecreate(dryRun.Output, cfg.ProjectName, name))
            {
                entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Changed, Field = "config" });
            }
            else if (!runningSet.Contains(name))
            {
                // Stopped or crashed: apply starts it again.
                entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Changed, Field = "state", Reason = "not running" });
            }
            else
            {
                entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Unchanged });
            }
        }

        foreach (var name in existingSet.Except(desired).Order(StringComparer.Ordinal))
        {
            entries.Add(new DiffEntry { ServiceName = name, Kind = DiffKind.Removed });
        }

        return entries;
    }

    private static List<DiffEntry> Unknown(IEnumerable<string> services, string reason)
        => [.. services.Select(s => new DiffEntry { ServiceName = s, Kind = DiffKind.Unknown, Reason = reason })];

    /// <summary>
    /// Stops plan (and so apply) when a service would start on a new, empty volume while its data is
    /// somewhere else: the running container has a volume or a folder at the same path that isn't the
    /// volume the compose file names. Every service deployed before Deployify mounted the AppHost's
    /// volumes is in that case (a database kept its data in the image's anonymous volume). The message
    /// says how to carry the data over, or how to start empty on purpose. Once the volume exists, the
    /// check passes, and the next apply moves the service onto it.
    /// </summary>
    private static async Task CheckVolumeDataAsync(
        IReadOnlyList<ComposeService> services, ComposeTargetConfig cfg, ComposeRunner runner, CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var svc in services.Where(s => s.Mounts.Any(m => m.IsVolume)))
        {
            IReadOnlyList<ComposeContainerStatus>? containers = null;
            foreach (var mount in svc.Mounts.Where(m => m.IsVolume))
            {
                var volume = $"{cfg.ProjectName}_{mount.Source}";
                if (await runner.VolumeExistsAsync(volume, ct))
                {
                    continue;
                }

                containers ??= await runner.GetServiceContainersAsync(svc.Name, ct);
                if (containers.SelectMany(c => (c.Mounts ?? []).Select(m => (Container: c, Mount: m)))
                        .FirstOrDefault(x => x.Mount.Destination == mount.Target) is not { Container: { } container, Mount: { } old })
                {
                    continue; // nothing there yet: Compose creates the volume
                }

                var id = container.Id.Length > 12 ? container.Id[..12] : container.Id;
                var where = old.Type == "volume" ? $"volume {old.Name}" : $"{old.Source} on the host";
                problems.Add(
                    $"{svc.Name} keeps its data at {mount.Target} in {where}. This version mounts the volume {volume} there, " +
                    "which doesn't exist yet and would start empty. To carry the data over, run:\n" +
                    $"    docker stop {id}\n" +
                    $"    docker volume create --label com.docker.compose.project={cfg.ProjectName} --label com.docker.compose.volume={mount.Source} {volume}\n" +
                    $"    docker run --rm --volumes-from {id}:ro -v {volume}:/to alpine cp -a {mount.Target}/. /to/\n" +
                    "  To start with an empty volume instead, run only the 'docker volume create' line.");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Some data would be left behind, so nothing was changed.\n" + string.Join("\n", problems.Select(p => "- " + p)));
        }
    }

    /// <summary>
    /// <c>up --dry-run</c> names every container it would create or recreate, e.g.
    /// <c>DRY-RUN MODE -  Container shop-api-1  Recreate</c>.
    /// </summary>
    internal static bool WouldRecreate(string dryRunOutput, string projectName, string serviceName)
        => System.Text.RegularExpressions.Regex.IsMatch(dryRunOutput,
            $@"\b{System.Text.RegularExpressions.Regex.Escape(projectName)}[-_]{System.Text.RegularExpressions.Regex.Escape(serviceName)}[-_]\d+\s+(Recreate|Create)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        var mergedPath = Path.Combine(outputDirectory, "compose.yml");

        if (!File.Exists(mergedPath))
        {
            return
            [
                .. services.Select(s => new DeploymentResult { ServiceName = s.Name, Success = false, Error = $"compose.yml not found at {mergedPath}. Run 'deployify plan' first." })
            ];
        }

        var runner = Runner(config, cfg);

        // Ensure infrastructure exists
        await runner.EnsureNetworkAsync(ct);

        // Bring everything up using the file plan already wrote
        var profiles = cfg.GenerateProfiles ? new[] { "prod" } : null;
        var (ok, output) = await runner.UpAsync(mergedPath, profiles, forceRecreate: false, ct: ct);

        if (!ok)
        {
            logger.LogError("docker compose up failed: {Output}", output);
            return
            [
                .. services.Select(s => new DeploymentResult { ServiceName = s.Name, Success = false, Error = output.Trim() })
            ];
        }

        logger.LogInformation("docker compose up succeeded:\n{Output}", output);
        await RemoveLegacyNetworkAsync(runner, ct);
        await SaveServicesAsync(runner, [mergedPath], [.. services.Select(s => s.Name)], cfg, ct);

        HashSet<string> nowRunning;
        try
        {
            nowRunning = (await runner.GetRunningServicesAsync(mergedPath, ct)).ToHashSet();
        }
        catch (InvalidOperationException ex)
        {
            return
            [
                .. services.Select(s => new DeploymentResult
                {
                    ServiceName = s.Name, DeploymentId = $"{cfg.ProjectName}/{s.Name}", Success = false,
                    Error = $"docker compose up succeeded, but whether it started couldn't be checked: {ex.Message}"
                })
            ];
        }

        return
        [
            .. services.Select(s => new DeploymentResult { ServiceName = s.Name, DeploymentId = $"{cfg.ProjectName}/{s.Name}", Success = nowRunning.Contains(s.Name), Error = nowRunning.Contains(s.Name) ? null : "Service did not start — check logs." })
        ];
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    private const string ConfigFilesKey = "configFiles";

    private static IEnumerable<string>? Profiles(ComposeTargetConfig cfg) => cfg.GenerateProfiles ? new[] { "prod" } : null;

    public async Task<string?> GetUnavailableReasonAsync(EnvironmentConfig config, CancellationToken ct = default)
        => await CliProblemAsync(config, ct);

    /// <summary>
    /// Records the image ID the service's containers run, the compose files they were created from (Compose
    /// keeps those paths in a container label) and the service as it was saved when it was deployed
    /// (<see cref="ComposeSavedService"/>). Without a saved one, which a service deployed by an earlier Deployify
    /// doesn't have, it saves the container's environment: the compose files are the next version's by now.
    /// </summary>
    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var containers = await Runner(config, GetConfig(config)).GetServiceContainersAsync(service, ct);
        var current = containers.FirstOrDefault(c => c.Status == "running") ?? containers.FirstOrDefault();
        if (current is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = false };
        }

        var data = new Dictionary<string, string>();
        if (current.ConfigFiles is { } files)
        {
            data[ConfigFilesKey] = files;
            if (current.ConfigHash is { } hash &&
                ComposeSavedService.PathOf(ComposeSavedService.OutputDirectory(files), service, hash) is var saved && File.Exists(saved))
            {
                data[SavedServiceKey] = saved;
                data[ConfigHashKey] = hash;
            }
            else if (current.Env is { } env && await BackUpEnvironmentAsync(files, service, current.ImageId, env, ct) is { } backup)
            {
                data[EnvBackupKey] = backup;
            }
        }

        return new ServiceSnapshot { ServiceName = service, Existed = true, Revision = current.ImageId, Data = data };
    }

    /// <summary>
    /// Saves services as they now run, for a later rollback: <paramref name="files"/> are the compose files they were just brought up
    /// from. The deployment itself worked, so a service that can't be saved is only a warning.
    /// </summary>
    private async Task SaveServicesAsync(
        ComposeRunner runner, IReadOnlyList<string> files, IReadOnlyList<string> services, ComposeTargetConfig cfg, CancellationToken ct)
    {
        try
        {
            string? project = null;
            foreach (var service in services)
            {
                if ((await runner.GetServiceContainersAsync(service, ct)).FirstOrDefault()?.ConfigHash is not { } hash)
                {
                    continue; // scaled to 0
                }

                project ??= await runner.ResolveConfigAsync(files, Profiles(cfg), ct);
                if (ComposeSavedService.Extract(project, service, SidecarName(service)) is { } content)
                {
                    var path = ComposeSavedService.PathOf(ComposeSavedService.OutputDirectory(files[0]), service, hash);
                    await ComposeSavedService.WriteAsync(path, service, content, ct);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not save {Names} for a later rollback ({Message}); it will restore the image and environment only.",
                string.Join(", ", services), ex.Message);
        }
    }

    private const string SavedServiceKey = "savedService";
    private const string ConfigHashKey = "configHash";
    private const string EnvBackupKey = "envBackup";
    private const int EnvBackupsKept = 5;

    /// <summary>
    /// Saves the container's environment next to the compose files, in
    /// <c>.deployify-rollback/{service}.{image}.json</c>, readable by the owner only like the
    /// generated .env files, since it holds the same secrets. The journal records only the path.
    /// </summary>
    private async Task<string?> BackUpEnvironmentAsync(
        string configFiles, string service, string imageId, IReadOnlyList<string> env, CancellationToken ct)
    {
        try
        {
            var dir = Path.Combine(ComposeSavedService.OutputDirectory(configFiles), ComposeSavedService.FolderName);
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"{service}.{ComposeRolloutHealth.ShortHex(imageId)}.json");
            await WriteOwnerOnlyAsync(path, JsonSerializer.Serialize(env), ct);

            // Keep the newest few per service.
            foreach (var old in new DirectoryInfo(dir).GetFiles($"{service}.*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(EnvBackupsKept))
            {
                old.Delete();
            }

            return path;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not save the environment of {Name} ({Message}); a rollback will restore its image only.",
                service, ex.Message);
            return null;
        }
    }

    private static Task WriteOwnerOnlyAsync(string path, string content, CancellationToken ct)
        => ComposeFileGenerator.WriteSecretFileAsync(path, content, ct);

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var mergedPath = Path.Combine(outputDirectory, "compose.yml");
        if (!File.Exists(mergedPath))
        {
            return new AppliedRevision
            {
                ServiceName = service, Success = false,
                Error = $"compose.yml not found at {mergedPath}. Run 'deployify plan' first."
            };
        }

        var runner = Runner(config, cfg);
        await runner.EnsureNetworkAsync(ct);

        var (ok, output) = await runner.UpServiceAsync([mergedPath], service, Profiles(cfg), ct);
        if (!ok)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = output.Trim() };
        }

        if (manifest.Resources.TryGetValue(service, out var resource) && resource.HasDaprSidecar &&
            await RecreateSidecarAsync(runner, [mergedPath], service, cfg, ct) is { } sidecarError)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = sidecarError };
        }

        await SaveServicesAsync(runner, [mergedPath], [service], cfg, ct);
        var containers = await runner.GetServiceContainersAsync(service, ct);
        var container = containers.FirstOrDefault(c => c.Status == "running") ?? containers.FirstOrDefault();
        return container is null
            ? new AppliedRevision { ServiceName = service, Success = false, Error = "no container was created" }
            : new AppliedRevision { ServiceName = service, Success = true, Revision = container.ImageId };
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
        => ComposeRolloutHealth.Evaluate(await Runner(config, GetConfig(config)).GetServiceContainersAsync(service, ct), revision);

    /// <summary>
    /// Brings the service back up as it was saved when it was deployed, on its previous image ID: a small
    /// override file pins the image and never pulls. A service without a saved file comes up from the
    /// current compose files, with its old image and environment only. A service this rollout created has
    /// its containers removed. The old image must still be in the local image store.
    /// </summary>
    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var runner = Runner(config, cfg);
        var service = snapshot.ServiceName;
        var containers = await runner.GetServiceContainersAsync(service, ct);

        if (snapshot is not { Existed: true, Revision: { } previous })
        {
            if (!snapshot.Existed)
            {
                await runner.RemoveContainersAsync(containers.Select(c => c.Id), ct);
                logger.LogInformation("Removed the containers of new service {Name}.", service);
            }

            return null;
        }

        var savedPath = snapshot.Data.GetValueOrDefault(SavedServiceKey);
        if (savedPath is not null && !File.Exists(savedPath))
        {
            logger.LogWarning("The saved configuration of {Name} ({Path}) is gone; restoring its image only.", service, savedPath);
            savedPath = null;
        }

        IReadOnlyList<string>? environment = null;
        if (snapshot.Data.TryGetValue(EnvBackupKey, out var envBackup))
        {
            if (File.Exists(envBackup))
            {
                environment = JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(envBackup, ct));
            }
            else
            {
                logger.LogWarning("The saved environment of {Name} ({Path}) is gone; restoring its image only.", service, envBackup);
            }
        }

        // Nothing to undo only when neither the image nor the configuration changed: a rollout that
        // changed only config or secrets keeps the image, and must still get its old ones back.
        if (containers.Count > 0 && containers.All(c => c.ImageId == previous &&
                (savedPath is not null ? c.ConfigHash == snapshot.Data.GetValueOrDefault(ConfigHashKey) : SameEnvironment(c.Env, environment))))
        {
            return previous;
        }

        var configFiles = snapshot.Data.GetValueOrDefault(ConfigFilesKey) ?? "";
        var files = savedPath is not null ? [savedPath] : ComposeSavedService.Split(configFiles);
        if (files.Count == 0 || !files.All(File.Exists))
        {
            throw new InvalidOperationException(
                $"The compose files {service} was created from are gone ({(files.Count == 0 ? "not recorded" : string.Join(", ", files))}), " +
                "so it can't be brought back up.");
        }

        if (savedPath is null)
        {
            logger.LogWarning("There is no saved configuration of {Name}, so its arguments, mounts and other settings stay as they are in {Files}.",
                service, string.Join(", ", files));
        }

        // Owner-only: with the environment it holds the same secrets as the .env files.
        var overridePath = Path.Combine(ComposeSavedService.OutputDirectory(files[0]), $"rollback.{service}.override.yml");
        files.Remove(overridePath); // in the label of a container that an earlier rollback brought back
        await WriteOwnerOnlyAsync(overridePath, ComposeRolloutHealth.PinImageOverride(service, previous, environment), ct);

        var (ok, output) = await runner.UpServiceAsync([.. files, overridePath], service, Profiles(cfg), ct);
        if (!ok)
        {
            throw new InvalidOperationException(
                $"Could not bring {service} back up on {ComposeRolloutHealth.Short(previous)}: {output.Trim()}");
        }

        var sidecar = await runner.GetServiceContainersAsync(SidecarName(service), ct);
        var hadSidecar = savedPath is null ? sidecar.Count > 0 : await ComposeSavedService.HasServiceAsync(savedPath, SidecarName(service), ct);
        if (!hadSidecar)
        {
            await runner.RemoveContainersAsync(sidecar.Select(c => c.Id), ct); // the new version's
        }
        else if (await RecreateSidecarAsync(runner, [.. files, overridePath], service, cfg, ct) is { } sidecarError)
        {
            throw new InvalidOperationException($"Brought {service} back up, but not its Dapr sidecar: {sidecarError}");
        }

        if (savedPath is not null)
        {
            // The override changed its hash: the next rollout looks for it under the new one.
            await SaveServicesAsync(runner, [.. files, overridePath], [service], cfg, ct);
        }

        logger.LogInformation("Brought {Name} back up on image {Image}.", service, previous);
        return previous; // image IDs are immutable: wait for this very one
    }

    /// <summary>
    /// True when a container runs with <paramref name="saved"/> (in any order), or when there is no
    /// saved environment to compare with.
    /// </summary>
    internal static bool SameEnvironment(IReadOnlyList<string>? current, IReadOnlyList<string>? saved)
        => saved is null || (current is not null && current.ToHashSet(StringComparer.Ordinal).SetEquals(saved));

    private static string SidecarName(string service) => $"{service}-dapr";

    /// <summary>
    /// Recreates a service's Dapr sidecar after the service was brought up on its own. The sidecar shares
    /// the service's network namespace (<c>network_mode: service:...</c>), which belongs to the container
    /// it started with: once that container is replaced, the sidecar can't reach the new one. Its own
    /// configuration is unchanged, so only <c>--force-recreate</c> replaces it. Returns the error, or null.
    /// </summary>
    private static async Task<string?> RecreateSidecarAsync(
        ComposeRunner runner, IReadOnlyList<string> files, string service, ComposeTargetConfig cfg, CancellationToken ct)
    {
        var (ok, output) = await runner.UpServiceAsync(files, SidecarName(service), Profiles(cfg), ct, forceRecreate: true);
        return ok ? null : output.Trim();
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// The rollout brings services up one at a time with --no-deps, so finish with the same
    /// whole-project up as a plain apply, which removes containers of services no longer in
    /// the manifest. Every remaining service is already up to date, so nothing else changes.
    /// </summary>
    public async Task CompleteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var runner = Runner(config, cfg);
        var (ok, output) = await runner.UpAsync(
            Path.Combine(outputDirectory, "compose.yml"), Profiles(cfg), forceRecreate: false, ct: ct);
        if (!ok)
        {
            throw new InvalidOperationException(output.Trim());
        }

        await RemoveLegacyNetworkAsync(runner, ct);

        // Also the services that were up to date, which the rollout didn't bring up itself.
        await SaveServicesAsync(runner, [Path.Combine(outputDirectory, "compose.yml")], await ComposeServicesAsync(runner, ct), cfg, ct);
    }

    /// <summary>The project's services that have containers, without the sidecars, which are saved with their service.</summary>
    private static async Task<IReadOnlyList<string>> ComposeServicesAsync(ComposeRunner runner, CancellationToken ct)
    {
        var names = (await runner.GetProjectServicesAsync(ct, servicesOnly: true)).ToHashSet(StringComparer.Ordinal);
        return [.. names.Where(n => !(n.EndsWith("-dapr", StringComparison.Ordinal) && names.Contains(n[..^5])))];
    }

    /// <summary>
    /// After a whole-project up, removes the <c>{project}_{project}</c> network earlier versions ran the
    /// services on; every container is on the project network by then. A deploy that worked doesn't fail
    /// over it: the network is left with a warning, and destroy removes it.
    /// </summary>
    private async Task RemoveLegacyNetworkAsync(ComposeRunner runner, CancellationToken ct)
    {
        try
        {
            if (await runner.RemoveLegacyNetworkAsync(ct))
            {
                logger.LogInformation("Removed network {Network}, which earlier Deployify versions used.", runner.LegacyNetwork);
            }
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Could not remove the old network {Network} ({Message}); 'deployify destroy' removes it.",
                runner.LegacyNetwork, ex.Message);
        }
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>
    /// The services with containers in this Compose project. The project name is the ownership
    /// marker: Compose labels every container with it. Dapr sidecars (<c>svc-dapr</c>) count as
    /// part of their service.
    /// </summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        if (await CliProblemAsync(config, ct) is { } problem)
        {
            throw new InvalidOperationException(FirstUpper(problem) + ".");
        }

        var services = await Runner(config, cfg).GetProjectServicesAsync(ct);
        var set = services.ToHashSet(StringComparer.Ordinal);
        return
        [
            .. services
                .Where(s => !(s.EndsWith("-dapr", StringComparison.Ordinal) && set.Contains(s[..^5])))
                .Select(s => new ManagedService(s))
        ];
    }

    /// <summary>Stops and removes the service's containers, and its Dapr sidecar's.</summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var runner = Runner(config, GetConfig(config));
        foreach (var name in new[] { service, service + "-dapr" })
        {
            var containers = await runner.GetServiceContainersAsync(name, ct);
            await runner.RemoveContainersAsync(containers.Select(c => c.Id), ct);
        }
    }

    /// <summary>The project network, and with --volumes the project's and the declared named volumes.</summary>
    public Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return Runner(config, cfg).RemoveProjectResourcesAsync(options.RemoveVolumes, ct);
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var kept = new List<string> { "images in the local image store" };
        if (!options.RemoveVolumes)
        {
            kept.Add("volumes (pass --volumes to remove them)");
        }

        return Task.FromResult<IReadOnlyList<string>>(kept);
    }

    public async Task PublishAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string appHostDirectory,
        CancellationToken ct = default)
        => await publisher.PublishAsync(manifest, config, appHostDirectory, ct);

    // ── Explain ───────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);

        return [
            .. services.Select(svc => new ServiceExplanation
            {
                Name = svc.Name,
                Image = svc.Image,
                ImageTag = svc.ImageTag,
                Count = svc.Replicas,
                Env = ResolvedEnvironment.ForDisplay(svc.Env, svc.SecretEnv),
                Ports = [.. svc.Ports.Select(p => ComposeFileGenerator.PortMapping(p, cfg) is { } published
                    ? published.Replace($":{p.ContainerPort}/", $"→{p.ContainerPort}/", StringComparison.Ordinal)
                    : $"{p.ContainerPort}/{p.Protocol} (internal, not published)")],
                Dependencies = svc.Uses,
                AdditionalInfo = new Dictionary<string, string>
                {
                    ["restart"] = svc.RestartPolicy,
                    ["profiles"] = svc.Profiles.Count > 0 ? string.Join(", ", svc.Profiles) : "none",
                    ["volumes"] = svc.Mounts.Count + svc.BindMounts.Count > 0
                        ? string.Join(", ", svc.Mounts.Select(m => $"{m.Source} → {m.Target}{(m.ReadOnly ? " (read-only)" : "")}").Concat(svc.BindMounts))
                        : "none",
                    ["network"] = cfg.ProjectName,
                    ["type"] = svc.IsProjectService ? "project" : "container",
                    ["healthcheck"] = svc.HealthCheck?.ToString() ?? "none"
                }
            })
        ];
    }

    // ── Graph ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);

        return [
            .. services
                .SelectMany(svc => svc.Uses.Select(dep =>
                    new ServiceDependency { From = dep, To = svc.Name }))
        ];
    }

    // ── Diff ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var services = await _generator.GenerateAsync(manifest, config, cfg, ct);
        return await CompareWithRunningAsync(config, services, cfg, outputDirectory, ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static ComposeTargetConfig GetConfig(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue("compose", out var raw) && raw is JsonElement el
            ? el.Deserialize<ComposeTargetConfig>(TargetConfigJsonOptions.Default) ?? new ComposeTargetConfig()
            : new ComposeTargetConfig();

        // Before anything runs Compose, which would refuse it with a less helpful message.
        ComposeProjectName.EnsureValid(cfg.ProjectName);
        return cfg;
    }
}
