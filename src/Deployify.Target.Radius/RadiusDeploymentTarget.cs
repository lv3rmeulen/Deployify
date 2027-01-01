using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Radius;

/// <summary>
/// Deploys an Aspire app to Radius as one application: projects and containers become
/// <c>Applications.Core/containers</c>, secret values go in <c>secretStores</c>, and services with an
/// external HTTP binding are routed by a <c>gateway</c>. Deployify writes the Bicep and runs
/// <c>rad deploy</c>; Radius does the provisioning.
///
/// Output: <c>{outputDir}/{application}.bicep</c>. It holds no secret values (they are Bicep
/// parameters, passed from a temporary file at apply).
///
/// Radius has no preview, so plan and diff compare the Bicep with what <c>rad resource show</c>
/// reports for each container: image, replicas, ports and environment variables. Secret values
/// can't be read back, so a changed secret doesn't show up in the plan.
/// </summary>
public sealed partial class RadiusDeploymentTarget(IPublisher publisher, IProcessRunner processes, ILogger<RadiusDeploymentTarget> logger)
    : IDeploymentTarget, IResourceLifecycle, IServiceLogSource
{
    public const string Id = "radius";

    private readonly RadiusAppGenerator _generator = new();

    public DeploymentTargetType TargetType { get; } = DeploymentTargetType.Parse(Id);

    public string DisplayName => "Radius";

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var args = new List<string> { "resource", "list", "--output", "json" };
        args.AddRange(cfg.Scope(withEnvironment: true));
        try
        {
            var result = await Cli(cfg).RunAsync(args, TimeSpan.FromSeconds(60), ct: ct);
            return result.Ok ? (true, null) : (false, $"rad resource list exited with {result.ExitCode}: {result.ErrorOrOutput.Trim()}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            return (false, ex.Message);
        }
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        foreach (var problem in app.Problems)
        {
            logger.LogWarning("{Problem}", problem);
        }

        return await RadiusAppGenerator.WriteAsync(app, cfg, outputDirectory, ct);
    }

    // ── Validate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        var files = await RadiusAppGenerator.WriteAsync(app, cfg, outputDirectory, ct);
        var errors = new List<string>(app.Problems);
        errors.AddRange(app.Unresolved.Select(u => $"unresolved placeholder {u}"));
        return [new ValidationResult { ArtifactName = files[0], Errors = errors }];
    }

    // ── Plan and diff ─────────────────────────────────────────────────────────

    public async Task<PlanResult> PlanAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        await RadiusAppGenerator.WriteAsync(app, cfg, outputDirectory, ct);
        var entries = await CompareAsync(app, Cli(cfg), ct);
        return PlanResult.FromDiff(Collapse(entries));
    }

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        return await CompareAsync(app, Cli(cfg), ct);
    }

    /// <summary>One entry per difference, or one Unchanged entry for a container that matches.</summary>
    private async Task<IReadOnlyList<DiffEntry>> CompareAsync(GeneratedApp app, RadCli cli, CancellationToken ct)
    {
        var live = (await cli.ListContainersAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var entries = new List<DiffEntry>();

        foreach (var container in app.Containers)
        {
            if (!live.Contains(container.Name))
            {
                entries.Add(new DiffEntry { ServiceName = container.Resource, Kind = DiffKind.Added });
                continue;
            }

            try
            {
                var resource = await cli.ShowContainerAsync(container.Name, ct);
                if (resource is null)
                {
                    entries.Add(new DiffEntry { ServiceName = container.Resource, Kind = DiffKind.Added });
                    continue;
                }

                var changes = RadiusDiff.Compare(container, resource).ToList();
                if (changes.Count == 0)
                {
                    entries.Add(new DiffEntry { ServiceName = container.Resource, Kind = DiffKind.Unchanged });
                }
                else
                {
                    entries.AddRange(changes);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
            {
                entries.Add(new DiffEntry { ServiceName = container.Resource, Kind = DiffKind.Unknown, Reason = ex.Message });
            }
        }

        var desired = app.Containers.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        entries.AddRange(live.Where(name => !desired.Contains(name)).Order(StringComparer.Ordinal)
            .Select(name => new DiffEntry { ServiceName = name, Kind = DiffKind.Removed }));
        return entries;
    }

    /// <summary>One plan line per service: several changed fields of one container are one update.</summary>
    private static IEnumerable<DiffEntry> Collapse(IEnumerable<DiffEntry> entries)
        => entries.GroupBy(e => e.ServiceName).Select(g => g.First());

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateCheckedAsync(manifest, config, cfg, ct);
        var files = await RadiusAppGenerator.WriteAsync(app, cfg, outputDirectory, ct);
        var bicep = Path.GetFullPath(files[0]);

        var error = await DeployAsync(app, cfg, bicep, ct);
        if (error is null)
        {
            logger.LogInformation("Radius application '{App}' is deployed.", app.ApplicationName);
        }

        return
        [
            .. app.Containers.Select(c => new DeploymentResult
            {
                ServiceName = c.Resource,
                DeploymentId = app.ApplicationName,
                Success = error is null,
                Error = error
            })
        ];
    }

    /// <summary>Runs <c>rad deploy</c> on <paramref name="bicep"/>, with the app's secret values. Returns why it failed, or null.</summary>
    private async Task<string?> DeployAsync(GeneratedApp app, RadiusTargetConfig cfg, string bicep, CancellationToken ct)
    {
        var args = new List<string> { "deploy", Path.GetFileName(bicep) };
        args.AddRange(cfg.Scope(withEnvironment: true));

        // Secret values travel in a file only this user can read, which is deleted afterwards:
        // an argument would show up in the process list.
        string? secretsDirectory = null;
        try
        {
            if (app.Secrets.Count > 0)
            {
                secretsDirectory = Path.Combine(Path.GetTempPath(), "deployify-radius-" + Guid.NewGuid().ToString("N"));
                CreatePrivateDirectory(secretsDirectory);
                var parameters = Path.Combine(secretsDirectory, "parameters.json");
                await File.WriteAllTextAsync(parameters, app.ToParametersJson(), new UTF8Encoding(false), ct);
                args.AddRange(["--parameters", "@" + parameters]);
            }

            logger.LogInformation("Running rad deploy for application '{App}'.", app.ApplicationName);
            var result = await Cli(cfg).RunAsync(
                args, TimeSpan.FromMinutes(Math.Max(1, cfg.DeployTimeoutMinutes)),
                sensitive: app.Secrets.Count > 0, workingDirectory: Path.GetDirectoryName(bicep), ct: ct);

            return result.Ok ? null : $"rad deploy exited with {result.ExitCode}: {result.ErrorOrOutput.Trim()}";
        }
        finally
        {
            if (secretsDirectory is not null)
            {
                try
                {
                    Directory.Delete(secretsDirectory, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Couldn't delete the temporary parameters folder {Path}: {Message}", secretsDirectory, ex.Message);
                }
            }
        }
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // Under the user's own temp folder, which other users can't read.
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // ── Publish ───────────────────────────────────────────────────────────────

    public Task PublishAsync(AspireManifest manifest, EnvironmentConfig config, string appHostDirectory, CancellationToken ct = default)
    {
        if (manifest.Resources.Values.Any(r => r.IsDeployable && r.IsBuiltImage) &&
            string.IsNullOrWhiteSpace(config.ContainerRegistry))
        {
            throw new InvalidOperationException(
                "Set ContainerRegistry to a registry the cluster Radius runs on can pull from, " +
                "so the images Deployify builds can be deployed.");
        }

        return publisher.PublishAsync(manifest, config, appHostDirectory, ct);
    }

    // ── Explain and graph ─────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        return
        [
            .. app.Containers.Select(c =>
            {
                var info = new Dictionary<string, string> { ["application"] = app.ApplicationName, ["container"] = c.Name };
                if (c.IsPublic && c.Route is not null)
                {
                    info["route"] = c.Route;
                }

                if (c.Probes.Count > 0)
                {
                    info["probes"] = string.Join(", ", c.Probes);
                }

                var (image, tag) = SplitImage(c.Image);
                return new ServiceExplanation
                {
                    Name = c.Resource,
                    Image = image,
                    ImageTag = tag,
                    Count = c.Replicas,
                    Env = c.DisplayEnv,
                    Ports = [.. c.Ports.Values.Distinct().Select(p => p.ToString())],
                    Dependencies = c.Dependencies,
                    AdditionalInfo = info
                };
            })
        ];
    }

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        var known = app.Containers.Select(c => c.Resource).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. app.Containers.SelectMany(c => c.Dependencies
                .Where(known.Contains)
                .Select(d => new ServiceDependency { From = c.Resource, To = d }))
        ];
    }

    /// <summary>Splits <c>repo:tag</c> or <c>repo@digest</c> for display.</summary>
    internal static (string? Image, string? Tag) SplitImage(string? image)
    {
        if (image is null)
        {
            return (null, null);
        }

        var at = image.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0)
        {
            return (image[..at], image[(at + 1)..]);
        }

        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? (image[..colon], image[(colon + 1)..]) : (image, null);
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The containers of the environment's application. The application is Deployify's (see
    /// <see cref="RadiusTargetConfig"/>), so every container in it counts as managed.
    /// </summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var names = await Cli(cfg).ListContainersAsync(ct);
        return [.. names.Select(name => new ManagedService(name, Id, config.Name))];
    }

    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var cli = Cli(cfg);
        var name = Names.Resource(service);

        await DeleteResourceAsync(cli, cfg, RadCli.ContainerType, name, ct);
        if (!options.KeepSecrets)
        {
            await DeleteResourceAsync(cli, cfg, RadCli.SecretStoreType, $"{name}-secrets", ct);
        }

        logger.LogInformation(
            "Removed {Service} from Radius application '{App}'. Its gateway route stays until the next apply.",
            service, cfg.EffectiveApplicationName);
    }

    private static async Task DeleteResourceAsync(RadCli cli, RadiusTargetConfig cfg, string type, string name, CancellationToken ct)
    {
        var args = new List<string> { "resource", "delete", type, name, "--yes" };
        args.AddRange(cfg.Scope(withEnvironment: false));
        var result = await cli.RunAsync(args, ct: ct);
        if (!result.Ok && !RadCli.IsNotFound(result))
        {
            result.EnsureSuccess($"rad resource delete {name}");
        }
    }

    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = RadiusTargetConfig.From(config);
        var app = cfg.EffectiveApplicationName;
        var args = new List<string> { "application", "delete", app, "--yes" };
        args.AddRange(cfg.Scope(withEnvironment: false));

        var result = await Cli(cfg).RunAsync(args, ct: ct);
        if (result.Ok)
        {
            return [$"Radius application '{app}' (and its gateway and secret stores)"];
        }

        if (RadCli.IsNotFound(result))
        {
            return [];
        }

        result.EnsureSuccess($"rad application delete {app}");
        return [];
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(
        [
            "the Radius environment, its recipes and registered cloud credentials",
            $"images in the container registry{(string.IsNullOrEmpty(config.ContainerRegistry) ? "" : $" {config.ContainerRegistry}")}"
        ]);

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The container's output through <c>rad resource logs containers</c>. rad can't filter by
    /// time or count lines, so <c>Tail</c> is applied here (when not following) and <c>Since</c> is refused.
    /// </summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (query.Since is not null)
        {
            throw new ServiceLogsException("rad can't read logs from a point in time. Leave out --since.");
        }

        var cfg = RadiusTargetConfig.From(config);
        var args = new List<string>
        {
            "resource", "logs", "containers", Names.Resource(query.Service), "--application", cfg.EffectiveApplicationName
        };
        args.AddRange(cfg.Scope(withEnvironment: false));
        if (query.Follow)
        {
            args.Add("--follow");
        }

        var tail = query.Follow ? null : query.Tail;
        var buffer = new Queue<ServiceLogLine>();

        await using var lines = processes.StreamAsync(new ProcessSpec(cfg.RadPath, args), ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool more;
            try
            {
                more = await lines.MoveNextAsync();
            }
            catch (ToolNotFoundException ex)
            {
                throw new ServiceLogsException(RadCli.NotInstalled(cfg.RadPath), ex);
            }

            if (!more)
            {
                break;
            }

            var line = new ServiceLogLine { Text = lines.Current.Text, IsError = lines.Current.IsStdErr };
            if (tail is null)
            {
                yield return line;
                continue;
            }

            buffer.Enqueue(line);
            if (buffer.Count > tail)
            {
                buffer.Dequeue();
            }
        }

        while (buffer.Count > 0)
        {
            yield return buffer.Dequeue();
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private RadCli Cli(RadiusTargetConfig cfg) => new(processes, cfg);

    private async Task<GeneratedApp> GenerateAppAsync(
        AspireManifest manifest, EnvironmentConfig config, RadiusTargetConfig cfg, CancellationToken ct)
    {
        var app = await _generator.GenerateAsync(manifest, config, cfg, ct);
        foreach (var warning in app.Warnings)
        {
            logger.LogWarning("{Warning}", warning);
        }

        return app;
    }

    /// <summary>Generates the app and refuses to go on when it can't be deployed as configured.</summary>
    private async Task<GeneratedApp> GenerateCheckedAsync(
        AspireManifest manifest, EnvironmentConfig config, RadiusTargetConfig cfg, CancellationToken ct)
    {
        var app = await GenerateAppAsync(manifest, config, cfg, ct);
        var errors = app.Problems.Concat(app.Unresolved.Select(u => $"unresolved placeholder {u}")).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "The app can't be deployed to Radius as configured:" + Environment.NewLine +
                string.Join(Environment.NewLine, errors.Select(p => "  - " + p)));
        }

        return app;
    }
}

/// <summary>Compares a generated container with the resource Radius reports for it.</summary>
internal static class RadiusDiff
{
    public static IEnumerable<DiffEntry> Compare(GeneratedContainer desired, JsonObject live)
    {
        var properties = live["properties"] as JsonObject;
        var container = properties?["container"] as JsonObject;

        var liveImage = Text(container?["image"]);
        if (!string.Equals(liveImage, desired.Image, StringComparison.Ordinal))
        {
            yield return Changed(desired, "image", liveImage, desired.Image);
        }

        var liveReplicas = Replicas(properties);
        if (liveReplicas != desired.Replicas)
        {
            yield return Changed(desired, "replicas", liveReplicas.ToString(), desired.Replicas.ToString());
        }

        var livePorts = (container?["ports"] as JsonObject)?
            .Select(p => $"{p.Key}:{Number(p.Value?["containerPort"])}").Order(StringComparer.Ordinal).ToList() ?? [];
        var desiredPorts = desired.Ports.Select(p => $"{p.Key}:{p.Value}").Order(StringComparer.Ordinal).ToList();
        if (!livePorts.SequenceEqual(desiredPorts, StringComparer.Ordinal))
        {
            yield return Changed(desired, "ports", string.Join(",", livePorts), string.Join(",", desiredPorts));
        }

        var liveEnv = container?["env"] as JsonObject ?? new JsonObject();
        foreach (var (key, value) in desired.PlainEnv)
        {
            var current = Text(liveEnv[key]?["value"]);
            if (!string.Equals(current, value, StringComparison.Ordinal))
            {
                yield return Changed(desired, $"env.{key}", current, value);
            }
        }

        // A secret's value can't be read back; only whether the variable is there.
        foreach (var key in desired.SecretEnv.Keys.Where(k => !liveEnv.ContainsKey(k)))
        {
            yield return Changed(desired, $"env.{key}", null, "****");
        }

        foreach (var key in liveEnv.Select(e => e.Key)
                     .Where(k => !desired.PlainEnv.ContainsKey(k) && !desired.SecretEnv.ContainsKey(k)))
        {
            yield return Changed(desired, $"env.{key}", Text(liveEnv[key]?["value"]), null);
        }
    }

    private static DiffEntry Changed(GeneratedContainer desired, string field, string? oldValue, string? newValue)
        => new()
        {
            ServiceName = desired.Resource,
            Kind = DiffKind.Changed,
            Field = field,
            OldValue = oldValue,
            NewValue = newValue
        };

    /// <summary>The <c>manualScaling</c> replica count; Radius runs one replica without the extension.</summary>
    private static int Replicas(JsonObject? properties)
    {
        if (properties?["extensions"] is JsonArray extensions)
        {
            foreach (var extension in extensions.OfType<JsonObject>())
            {
                if (Text(extension["kind"]) == "manualScaling" && Number(extension["replicas"]) is { } count)
                {
                    return count;
                }
            }
        }

        return 1;
    }

    private static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}
