using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Compose;

/// <summary>
/// Wraps the Docker Compose CLI.
/// Tries "docker compose" (plugin) first, falls back to "docker-compose" (standalone).
/// </summary>
/// <summary>What <c>docker compose up --dry-run</c> said (<paramref name="Output"/>), or why it said nothing (<paramref name="Problem"/>).</summary>
public sealed record ComposeDryRun(string? Output, string? Problem);

public sealed class ComposeRunner(
    ComposeTargetConfig config, ILogger logger, IProcessRunner? runner = null, ContainerRuntime runtime = ContainerRuntime.Docker)
{
    /// <summary>The engine's own CLI, for what Compose has no command for.</summary>
    private readonly string _tool = runtime == ContainerRuntime.Podman ? "podman" : "docker";

    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;
    private string? _resolvedBinary;
    private bool? _usePlugin;

    // ── Discovery ─────────────────────────────────────────────────────────────

    /// <summary>Returns true if any compose CLI is available on PATH.</summary>
    public static Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => IsAvailableAsync(ProcessRunner.Default, ct);

    /// <summary>Returns true if any compose CLI is available on PATH.</summary>
    public static async Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => await DetectCliAsync(runner, ct) is not null;

    /// <summary>
    /// The Compose CLI for <paramref name="runtime"/>, or why there is none. Podman isn't used unless the environment asks for it: a
    /// Docker that is only stopped must not get a second copy of the app in Podman.
    /// </summary>
    public static async Task<(ComposeCli? Cli, string? Problem)> FindCliAsync(
        IProcessRunner runner, ContainerRuntime runtime, CancellationToken ct = default)
    {
        if (runtime != ContainerRuntime.Podman)
        {
            return await DetectCliAsync(runner, ct) is { } docker ? (docker, null)
                : await ProbeAsync(runner, "podman", ["--version"], ct) is not null
                    ? (null, "neither 'docker compose' nor 'docker-compose' is installed. Podman is: set containerRuntime to Podman on the " +
                             "environment to deploy with it")
                    : (null, "neither 'docker compose' nor 'docker-compose' is installed");
        }

        if (await ProbeAsync(runner, "podman", ["--version"], ct) is not { } podman)
        {
            return (null, "containerRuntime is Podman, but 'podman' is not installed");
        }

        if (await ProbeAsync(runner, "podman", ["compose", "version"], ct) is not { } compose)
        {
            return (null, $"'podman compose' needs Docker Compose, {ComposeCli.OverrideVersion} or later, which isn't installed");
        }

        // podman-compose, another project, answers with a version of its own.
        return compose.Contains("podman-compose", StringComparison.OrdinalIgnoreCase)
            ? (null, "'podman compose' runs podman-compose, which has no 'up --dry-run' and no '!override'. Install Docker Compose, " +
                     $"{ComposeCli.OverrideVersion} or later; 'podman compose' uses it when it is there, or when PODMAN_COMPOSE_PROVIDER names it")
            : (new ComposeCli("podman", IsPlugin: true, ComposeCli.ParseVersion(compose))
            {
                Runtime = ContainerRuntime.Podman, PodmanVersion = ComposeCli.ParseVersion(podman)
            }, null);
    }

    /// <summary>The Compose CLI that will be used, with its version, or null if none is found.</summary>
    public static Task<ComposeCli?> DetectCliAsync(CancellationToken ct = default)
        => DetectCliAsync(ProcessRunner.Default, ct);

    /// <summary>
    /// The Compose CLI that will be used, with its version: the <c>docker compose</c> plugin, else a
    /// standalone <c>docker-compose</c>. Null if neither is found.
    /// </summary>
    public static async Task<ComposeCli?> DetectCliAsync(IProcessRunner runner, CancellationToken ct = default)
    {
        if (await ProbeAsync(runner, "docker", ["compose", "version", "--short"], ct) is { } plugin)
        {
            return new ComposeCli("docker", IsPlugin: true, ComposeCli.ParseVersion(plugin));
        }

        if (await ProbeAsync(runner, "docker-compose", ["version", "--short"], ct) is { } standalone)
        {
            return new ComposeCli("docker-compose", IsPlugin: false, ComposeCli.ParseVersion(standalone));
        }

        return null;
    }

    /// <summary>The probe's output when it ran and succeeded, else null.</summary>
    private static async Task<string?> ProbeAsync(IProcessRunner runner, string fileName, string[] args, CancellationToken ct)
    {
        try
        {
            var result = await runner.RunAsync(new ProcessSpec(fileName, args)
            {
                Timeout = TimeSpan.FromSeconds(30), Env = fileName == "podman" ? s_podmanEnv : null
            }, ct);
            return result.Ok ? result.Stdout : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ToolNotFoundException or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// For <c>podman compose</c>: without the notice it prints on every call, and without a <c>DOCKER_HOST</c>, which would send Compose to another
    /// engine than the one <c>podman</c> itself talks to.
    /// </summary>
    private static readonly Dictionary<string, string?> s_podmanEnv = new()
    {
        ["PODMAN_COMPOSE_WARNING_LOGS"] = "false", ["DOCKER_HOST"] = null
    };

    /// <summary>Problems already logged in this process, so each shows once per run.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_warned = new();

    // ── Core operations ───────────────────────────────────────────────────────

    /// <summary>
    /// Checks the Docker daemon is reachable. Uses <c>docker info</c>: Compose itself has
    /// no <c>info</c> subcommand, so the old <c>docker compose info</c> always failed.
    /// </summary>
    public async Task<(bool Ok, string? Error)> PingAsync(CancellationToken ct = default)
    {
        if (runtime == ContainerRuntime.Podman)
        {
            // podman itself needs no service, but Docker Compose talks to its API.
            var ls = await RunAsync(["ls", "-q"], ct);
            return ls.Ok
                ? (true, null)
                : (false, $"Docker Compose can't reach Podman's API: {ls.ErrorOrOutput.Trim()}\n" +
                          "On Linux, start it with 'systemctl --user enable --now podman.socket' (without --user for root); elsewhere, with " +
                          "'podman machine start'.");
        }

        var result = await RunDockerAsync(["info", "--format", "{{.ServerVersion}}"], ct);
        return result.ExitCode == 0
            ? (true, null)
            : (false, $"Docker daemon unreachable: {result.Stderr.Trim()}");
    }

    /// <summary>
    /// Runs "docker compose up -d" using the merged compose file,
    /// optionally scoped to specific profiles.
    /// </summary>
    public async Task<(bool Ok, string Output)> UpAsync(
        string composeFilePath,
        IEnumerable<string>? profiles = null,
        bool forceRecreate = false,
        CancellationToken ct = default)
    {
        var args = new List<string> { "-p", config.ProjectName };
        args.AddRange(ProfileArgs(profiles));
        args.AddRange(["-f", composeFilePath, "up", "-d"]);
        if (forceRecreate)
        {
            args.Add("--force-recreate");
        }

        args.Add("--remove-orphans");
        var result = await RunAsync(args, ct);
        return (result.ExitCode == 0, result.ExitCode == 0 ? result.Stdout : result.Stderr);
    }

    /// <summary>Returns running service names under the project.</summary>
    public async Task<IReadOnlyList<string>> GetRunningServicesAsync(
        string composeFilePath, CancellationToken ct = default)
    {
        var result = await RunAsync(
            ["-p", config.ProjectName, "-f", composeFilePath, "ps", "--services", "--filter", "status=running"], ct);
        if (result.ExitCode != 0)
        {
            // Returning an empty list here would make every service look new.
            throw new InvalidOperationException($"{_tool} compose could not list running services: {result.ErrorOrOutput.Trim()}");
        }

        return
        [
            .. result.Stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
        ];
    }

    /// <summary>Validates compose files using "config" (dry-run parse).</summary>
    public async Task<(bool Ok, string Output)> ValidateAsync(string composeFilePath, CancellationToken ct = default)
    {
        var result = await RunAsync(["-f", composeFilePath, "config", "--quiet"], ct);
        return (result.ExitCode == 0, result.ExitCode == 0 ? "Valid" : result.Stderr.Trim());
    }

    /// <summary>
    /// What "up" would change, from "docker compose up --dry-run" (Compose 2.18 or later): its output,
    /// or, when it gives none, why: no dry-run in this Compose, or the error the dry run stopped with.
    /// </summary>
    public async Task<ComposeDryRun> DryRunUpAsync(
        string composeFilePath, IEnumerable<string>? profiles = null, CancellationToken ct = default)
    {
        var args = new List<string> { "-p", config.ProjectName };
        args.AddRange(ProfileArgs(profiles));
        args.AddRange(["-f", composeFilePath, "up", "-d", "--dry-run"]);
        var result = await RunAsync(args, ct);
        var output = (result.Stdout.Trim() + "\n" + result.Stderr.Trim()).Trim();
        if (result.ExitCode == 0 || result.Stdout.Contains("DRY-RUN", StringComparison.Ordinal))
        {
            return new ComposeDryRun(output, null);
        }

        return new ComposeDryRun(null, result.Stderr.Contains("unknown flag", StringComparison.OrdinalIgnoreCase)
            ? "this docker compose has no 'up --dry-run' (needs Compose 2.18+)"
            : $"{_tool} compose up --dry-run failed: {result.ErrorOrOutput.Trim()}");
    }

    /// <summary>
    /// Creates the shared project network if it doesn't exist. Every compose file Deployify writes
    /// declares it <c>external</c>, so Compose fails without it: a network that can't be created
    /// throws here, with Docker's reason. Containers still on the network earlier versions used are
    /// connected to it as well (<see cref="MigrateLegacyNetworkAsync"/>).
    /// </summary>
    public async Task EnsureNetworkAsync(CancellationToken ct = default)
    {
        if (!(await RunDockerAsync(["network", "inspect", config.ProjectName], ct)).Ok)
        {
            var create = await RunDockerAsync(["network", "create", config.ProjectName], ct);
            // Another run may have created it in the meantime.
            if (!create.Ok && !(await RunDockerAsync(["network", "inspect", config.ProjectName], ct)).Ok)
            {
                throw new InvalidOperationException(
                    $"{_tool} could not create network {config.ProjectName}: {create.Stderr.Trim()}");
            }
        }

        await MigrateLegacyNetworkAsync(ct);
    }

    /// <summary>
    /// The network earlier Deployify versions ran the services on: the merged compose file let Compose
    /// create it, as <c>{project}_{project}</c>, while jobs ran on <c>{project}</c>.
    /// </summary>
    internal string LegacyNetwork => $"{config.ProjectName}_{config.ProjectName}";

    /// <summary>
    /// True when <see cref="LegacyNetwork"/> exists and Compose made it for this project. An unrelated
    /// network with the same name is never taken for it.
    /// </summary>
    public async Task<bool> HasLegacyNetworkAsync(CancellationToken ct = default)
    {
        if (runtime == ContainerRuntime.Podman)
        {
            return false; // the versions that used it only ran Docker
        }

        var inspect = await RunDockerAsync(
            ["network", "inspect", "--format", "{{index .Labels \"com.docker.compose.project\"}}", LegacyNetwork], ct);
        return inspect.Ok && inspect.Stdout.Trim() == config.ProjectName;
    }

    /// <summary>
    /// Connects every container still on <see cref="LegacyNetwork"/> to the project network too, under
    /// its service name, so containers created on the project network reach the ones not recreated
    /// yet, as in a rollout that brings services up one at a time. Does nothing without a legacy network.
    /// </summary>
    public async Task MigrateLegacyNetworkAsync(CancellationToken ct = default)
    {
        if (!await HasLegacyNetworkAsync(ct))
        {
            return;
        }

        foreach (var (id, service) in await LegacyNetworkContainersAsync(ct))
        {
            string[] args = service.Length > 0
                ? ["network", "connect", "--alias", service, config.ProjectName, id]
                : ["network", "connect", config.ProjectName, id];
            var connect = await RunDockerAsync(args, ct);
            if (!connect.Ok && !connect.Stderr.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{_tool} could not connect container {id} to network {config.ProjectName}: {connect.Stderr.Trim()}");
            }
        }
    }

    /// <summary>The containers attached to <see cref="LegacyNetwork"/>, with their Compose service names.</summary>
    private async Task<List<(string Id, string Service)>> LegacyNetworkContainersAsync(CancellationToken ct)
    {
        var list = await RunDockerAsync(
            ["network", "inspect", "--format", "{{range $id, $c := .Containers}}{{$id}}\n{{end}}", LegacyNetwork], ct);
        if (!list.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not inspect network {LegacyNetwork}: {list.Stderr.Trim()}");
        }

        var result = new List<(string, string)>();
        foreach (var id in list.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var label = await RunDockerAsync(
                ["inspect", "--format", "{{index .Config.Labels \"com.docker.compose.service\"}}", id], ct);
            result.Add((id, label.Ok ? label.Stdout.Trim() : ""));
        }

        return result;
    }

    /// <summary>
    /// Removes <see cref="LegacyNetwork"/> when Compose made it for this project, disconnecting the
    /// containers still attached to it first (they are on the project network too, see
    /// <see cref="MigrateLegacyNetworkAsync"/>). Returns whether it was there to remove; throws when
    /// Docker won't remove it.
    /// </summary>
    public async Task<bool> RemoveLegacyNetworkAsync(CancellationToken ct = default)
    {
        if (!await HasLegacyNetworkAsync(ct))
        {
            return false;
        }

        foreach (var (id, _) in await LegacyNetworkContainersAsync(ct))
        {
            var disconnect = await RunDockerAsync(["network", "disconnect", LegacyNetwork, id], ct);
            if (!disconnect.Ok)
            {
                throw new InvalidOperationException(
                    $"{_tool} could not disconnect container {id} from network {LegacyNetwork}: {disconnect.Stderr.Trim()}");
            }
        }

        var rm = await RunDockerAsync(["network", "rm", LegacyNetwork], ct);
        if (!rm.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not remove network {LegacyNetwork}: {rm.Stderr.Trim()}");
        }

        return true;
    }

    /// <summary>
    /// True when Docker has a volume named <paramref name="name"/>. Throws when Docker can't be asked, so an
    /// unreachable daemon is never taken for a missing volume.
    /// </summary>
    public async Task<bool> VolumeExistsAsync(string name, CancellationToken ct = default)
    {
        var inspect = await RunDockerAsync(["volume", "inspect", name], ct);
        if (inspect.Ok)
        {
            return true;
        }

        return inspect.Stderr.Contains("no such volume", StringComparison.OrdinalIgnoreCase)
            ? false
            : throw new InvalidOperationException($"{_tool} could not inspect volume {name}: {inspect.Stderr.Trim()}");
    }

    // ── Rollout ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The project's containers for one service, running or not. Throws when the Docker daemon
    /// can't be asked, so "unreachable" is never taken for "new service".
    /// </summary>
    public async Task<IReadOnlyList<ComposeContainerStatus>> GetServiceContainersAsync(
        string service, CancellationToken ct = default)
    {
        var ps = await RunDockerAsync(
        [
            "ps", "-a", "-q",
            "--filter", $"label=com.docker.compose.project={config.ProjectName}",
            "--filter", $"label=com.docker.compose.service={service}"
        ], ct);
        if (!ps.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not list the containers of '{service}': {ps.Stderr.Trim()}");
        }

        var ids = ps.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ids.Length == 0)
        {
            return [];
        }

        var inspect = await RunDockerAsync(["inspect", .. ids], ct);
        if (!inspect.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not inspect the containers of '{service}': {inspect.Stderr.Trim()}");
        }

        return ComposeContainerStatus.ParseInspect(inspect.Stdout);
    }

    /// <summary>
    /// The project's containers for one service, running or not: ID, name and state
    /// (<c>docker ps -a</c>). Throws when the Docker daemon can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<(string Id, string Name, string State)>> ListServiceContainersAsync(
        string service, CancellationToken ct = default)
    {
        var ps = await RunDockerAsync(
        [
            "ps", "-a",
            "--filter", $"label=com.docker.compose.project={config.ProjectName}",
            "--filter", $"label=com.docker.compose.service={service}",
            "--format", "{{.ID}}\t{{.Names}}\t{{.State}}"
        ], ct);
        if (!ps.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not list the containers of '{service}': {ps.Stderr.Trim()}");
        }

        return
        [
            .. ps.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => l.Split('\t'))
                .Where(p => p.Length >= 3)
                .Select(p => (p[0], p[1], p[2]))
        ];
    }

    /// <summary>
    /// <c>docker logs --timestamps</c> of one container: the container's stdout on stdout, its
    /// stderr on stderr. The last <paramref name="tail"/> lines (all when null), only lines since
    /// <paramref name="since"/>, and with <paramref name="follow"/> new lines until cancelled.
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> StreamContainerLogsAsync(
        string containerId, int? tail, DateTimeOffset? since, bool follow, CancellationToken ct = default)
    {
        var args = new List<string> { "logs", "--timestamps" };
        if (tail is { } n)
        {
            args.AddRange(["--tail", n.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }
        else if (runtime != ContainerRuntime.Podman)
        {
            args.AddRange(["--tail", "all"]); // Podman's --tail takes only a number, and it shows all without one
        }

        if (since is { } s)
        {
            args.AddRange(["--since", s.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (follow)
        {
            args.Add("--follow");
        }

        args.Add(containerId);

        // Logs can hold anything an app prints: never copy them into Deployify's own log.
        return _runner.StreamAsync(new ProcessSpec(_tool, args) { Sensitive = true }, ct);
    }

    /// <summary>
    /// Brings up one service from the given compose files without touching its dependencies
    /// (<c>up -d --no-deps service</c>); with <paramref name="forceRecreate"/>, recreates it even when
    /// its configuration is unchanged.
    /// </summary>
    public async Task<(bool Ok, string Output)> UpServiceAsync(
        IReadOnlyList<string> composeFiles, string service, IEnumerable<string>? profiles = null,
        CancellationToken ct = default, bool forceRecreate = false)
    {
        var args = new List<string> { "-p", config.ProjectName };
        args.AddRange(ProfileArgs(profiles));
        foreach (var file in composeFiles)
        {
            args.AddRange(["-f", file]);
        }

        args.AddRange(forceRecreate ? ["up", "-d", "--no-deps", "--force-recreate", service] : ["up", "-d", "--no-deps", service]);
        var result = await RunAsync(args, ct);
        return (result.ExitCode == 0, result.ExitCode == 0 ? result.Stdout : result.Stderr);
    }

    /// <summary>
    /// The project in <paramref name="composeFiles"/> as Compose resolves it, as JSON (<c>config --format json</c>). It holds the
    /// values of secrets, so it isn't logged.
    /// </summary>
    public async Task<string> ResolveConfigAsync(
        IReadOnlyList<string> composeFiles, IEnumerable<string>? profiles = null, CancellationToken ct = default)
    {
        var args = new List<string> { "-p", config.ProjectName };
        args.AddRange(ProfileArgs(profiles));
        foreach (var file in composeFiles)
        {
            args.AddRange(["-f", file]);
        }

        args.AddRange(["config", "--format", "json"]);
        var result = await RunAsync(args, ct, sensitive: true);
        return result.Ok
            ? result.Stdout
            : throw new InvalidOperationException($"{_tool} compose config failed: {result.Stderr.Trim()}");
    }

    /// <summary>
    /// Runs one service of <paramref name="composeFile"/> once, in the foreground, and returns
    /// its exit code and output (<c>run --rm --no-deps -T --name containerName service</c>).
    /// Cancelling stops the CLI; remove the container by <paramref name="containerName"/> then.
    /// The output isn't logged: a job can print anything.
    /// </summary>
    public async Task<ProcessResult> RunOnceAsync(
        string composeFile, string service, string containerName, IEnumerable<string>? profiles = null,
        CancellationToken ct = default)
    {
        var args = new List<string> { "-p", config.ProjectName };
        args.AddRange(ProfileArgs(profiles));
        args.AddRange(["-f", composeFile, "run", "--rm", "--no-deps", "-T", "--name", containerName, service]);
        await ResolveCliAsync(ct);
        return _usePlugin == true
            ? await _runner.RunAsync(new ProcessSpec(_tool, ["compose", .. args]) { Sensitive = true, Env = ComposeEnv }, ct)
            : await _runner.RunAsync(new ProcessSpec("docker-compose", [.. args]) { Sensitive = true }, ct);
    }

    /// <summary>Force-removes containers (stopping them first).</summary>
    public async Task RemoveContainersAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var list = ids.ToList();
        if (list.Count == 0)
        {
            return;
        }

        var result = await RunDockerAsync(["rm", "-f", .. list], ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not remove containers: {result.Stderr.Trim()}");
        }
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>
    /// Names of the services that have containers in this project, running or not. Throws when
    /// the Docker daemon can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetProjectServicesAsync(CancellationToken ct = default, bool servicesOnly = false)
    {
        // With servicesOnly, the containers of "docker compose run" (run-once jobs) are left out.
        string[] oneOff = servicesOnly ? ["--filter", "label=com.docker.compose.oneoff=False"] : [];
        var ps = await RunDockerAsync(
        [
            "ps", "-a", "--filter", $"label=com.docker.compose.project={config.ProjectName}", .. oneOff,
            "--format", runtime == ContainerRuntime.Podman
                ? "{{index .Labels \"com.docker.compose.service\"}}"
                : "{{.Label \"com.docker.compose.service\"}}"
        ], ct);
        if (!ps.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not list the containers of project '{config.ProjectName}': {ps.Stderr.Trim()}");
        }

        return
        [
            .. ps.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
        ];
    }

    /// <summary>
    /// Removes the project's network (when it exists) and, when asked, its volumes: those Compose made for
    /// this project (the <c>com.docker.compose.project</c> label), never a volume found only by its name.
    /// Returns what it removed.
    /// </summary>
    public async Task<IReadOnlyList<string>> RemoveProjectResourcesAsync(
        bool removeVolumes, CancellationToken ct = default)
    {
        var removed = new List<string>();
        if ((await RunDockerAsync(["network", "inspect", config.ProjectName], ct)).Ok)
        {
            var rm = await RunDockerAsync(["network", "rm", config.ProjectName], ct);
            if (!rm.Ok)
            {
                throw new InvalidOperationException($"{_tool} could not remove network {config.ProjectName}: {rm.Stderr.Trim()}");
            }

            removed.Add($"network {config.ProjectName}");
        }

        if (await RemoveLegacyNetworkAsync(ct))
        {
            removed.Add($"network {LegacyNetwork}");
        }

        if (!removeVolumes)
        {
            return removed;
        }

        var ls = await RunDockerAsync(["volume", "ls", "-q", "--filter", $"label=com.docker.compose.project={config.ProjectName}"], ct);
        if (!ls.Ok)
        {
            throw new InvalidOperationException($"{_tool} could not list volumes: {ls.Stderr.Trim()}");
        }

        var volumes = ls.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var volume in volumes)
        {
            if (!(await RunDockerAsync(["volume", "inspect", volume], ct)).Ok)
            {
                continue;
            }

            var rm = await RunDockerAsync(["volume", "rm", volume], ct);
            if (!rm.Ok)
            {
                throw new InvalidOperationException($"{_tool} could not remove volume {volume}: {rm.Stderr.Trim()}");
            }

            removed.Add($"volume {volume}");
        }

        return removed;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<ProcessResult> RunAsync(IEnumerable<string> args, CancellationToken ct, bool sensitive = false)
    {
        await ResolveCliAsync(ct);
        return _usePlugin == true
            ? await _runner.RunAsync(new ProcessSpec(_tool, ["compose", .. args]) { Log = logger, LogTag = "compose", Env = ComposeEnv, Sensitive = sensitive }, ct)
            : await _runner.RunAsync(new ProcessSpec("docker-compose", [.. args]) { Log = logger, LogTag = "compose", Sensitive = sensitive }, ct);
    }

    private Task<ProcessResult> RunDockerAsync(IReadOnlyList<string> args, CancellationToken ct)
        => _runner.RunAsync(new ProcessSpec(_tool, args) { Log = logger }, ct);

    private Dictionary<string, string?>? ComposeEnv => runtime == ContainerRuntime.Podman ? s_podmanEnv : null;

    private async Task ResolveCliAsync(CancellationToken ct)
    {
        if (_resolvedBinary is not null)
        {
            return;
        }

        var (cli, problem) = await FindCliAsync(_runner, runtime, ct);
        if (cli is null)
        {
            throw new InvalidOperationException($"Can't run Compose: {problem}.");
        }

        _resolvedBinary = cli.FileName;
        _usePlugin = cli.IsPlugin;
        logger.LogDebug("Using {Cli}.", cli.Description);
        foreach (var warning in cli.Warnings().Where(w => s_warned.TryAdd(w, true)))
        {
            logger.LogWarning("{Warning}", warning);
        }
    }

    private static IEnumerable<string> ProfileArgs(IEnumerable<string>? profiles)
        => (profiles ?? []).SelectMany(p => new[] { "--profile", p });
}
