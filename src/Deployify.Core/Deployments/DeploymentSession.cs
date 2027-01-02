using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Drift;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.Services;
using Deployify.Core.State;

namespace Deployify.Core.Deployments;

/// <summary>
/// Everything one run against an environment needs, resolved in one call by
/// <see cref="DeploymentSessionResolver"/>: the environment config, the target, the deployment
/// state (holding its lock when the run asked for one) and where parameter values come from.
/// Shared by the CLI commands and the Aspire <c>aspire deploy</c> integration.
/// </summary>
public sealed record DeploymentSession(
    IServiceProvider Services,
    EnvironmentConfig Config,
    string EnvName,
    DeploymentTargetType TargetType,
    IDeploymentTarget Target,
    string Directory) : IAsyncDisposable
{
    /// <summary>The environment's deployment state; holds the lock when the run asked for one.</summary>
    public required StateSession State { get; init; }

    /// <summary>
    /// A token that is cancelled with <paramref name="ct"/> or when the run loses the state lock
    /// (see <see cref="StateLease"/>). Run the locked work with it, so a run whose lock ran out stops
    /// instead of deploying alongside the run that took it over. Dispose it before the session.
    /// </summary>
    public CancellationTokenSource LinkToLock(CancellationToken ct)
        => CancellationTokenSource.CreateLinkedTokenSource(ct, State.LockLostToken);

    /// <summary>
    /// Releases the state lock, and stops the target's process when it runs in one (a plugin
    /// target starts again on its next use).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await State.DisposeAsync();
        }
        finally
        {
            if (Target is IStartableTarget and IAsyncDisposable process)
            {
                await process.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The Aspire AppHost project directory — used to resolve manifest resource paths.
    /// Differs from <see cref="Directory"/> when the state file is in a parent folder
    /// (e.g. repo root) and --project-path points to the AppHost subdirectory.
    /// </summary>
    public string AppHostDirectory { get; init; } = Directory;

    /// <summary>
    /// Generated parameter values held in an external secret backend, or null when the
    /// environment uses the inline backend (values kept in deployify-parameters.json).
    /// </summary>
    public GeneratedSecretSession? GeneratedSecrets { get; init; }

    /// <summary>Where this run reports progress, warnings and errors.</summary>
    public IDeploymentReporter Reporter { get; init; } = NullDeploymentReporter.Instance;

    /// <summary>
    /// A manifest someone else already wrote (the Aspire integration uses the one
    /// <c>aspire deploy</c> publishes). When set, <see cref="LoadManifestAsync"/> reads it as-is
    /// instead of generating one from the AppHost. Null for the CLI.
    /// </summary>
    public string? ManifestPath { get; init; }

    /// <summary>
    /// What the last <see cref="LoadManifestAsync"/> found about resources that won't be deployed.
    /// Its findings are already reported; commands that deploy check
    /// <see cref="ManifestAuditResult.Blocks"/> before changing anything.
    /// </summary>
    public ManifestAuditResult ManifestAudit { get; internal set; } = ManifestAuditResult.Empty;

    /// <summary>
    /// The run-once jobs the last <see cref="LoadManifestAsync"/> found, in the order apply runs
    /// them. Their problems are already in <see cref="ManifestAudit"/>.
    /// </summary>
    public JobPlan Jobs { get; private set; } = JobPlan.Empty;

    /// <summary>
    /// Adds the manifest resources that won't be deployed to <paramref name="plan"/>, so plan
    /// output lists them next to the changes.
    /// </summary>
    public PlanResult WithSkipped(PlanResult plan)
    {
        plan.Skipped = [.. ManifestAudit.Skipped];
        plan.Jobs = [.. Jobs.Jobs.Select(j => new PlanJob(j.Name, j.Needs, j.After, j.WaitedOnBy))];
        plan.ScheduledJobs = [.. Jobs.Scheduled.Select(j => new PlanScheduledJob(j.Name, j.Schedule!))];
        return plan;
    }

    /// <summary>Folder where generated artifacts are written.</summary>
    public string OutputDirectory => Path.Combine(Directory, Config.OutputPath);

    /// <summary>
    /// Writes newly generated secret values to the backend. Apply calls this before deploying,
    /// so a service is never started with a password that isn't stored anywhere.
    /// </summary>
    public async Task SaveGeneratedSecretsAsync(CancellationToken ct = default)
    {
        if (GeneratedSecrets is { Pending.Count: > 0 } session)
        {
            var count = session.Pending.Count;
            await session.FlushAsync(ct);
            Reporter.Info($"Stored {count} generated secret(s) in {session.Store.Description}.");
        }

        // Inline backend: generated values are in deployify-parameters.json; share them through remote state.
        await State.PushParametersAsync(ct);
    }

    /// <summary>Records where apply wrote each secret (locations and versions only) in the state file.</summary>
    public async Task SaveSecretReferencesAsync(CancellationToken ct = default)
    {
        if (!Config.Secrets.IsExternal || Config.Secrets.References.Count == 0)
        {
            return;
        }

        var stateManager = GetRequiredService<IStateManager>();
        var file = await stateManager.LoadFileAsync(Directory, ct);
        if (file.Environments.TryGetValue(EnvName, out var env))
        {
            env.Secrets.References = Config.Secrets.References;
            await stateManager.SaveFileAsync(file, Directory, ct);
        }
    }

    /// <summary>
    /// After a publish: stores the image digests it recorded in deployment state, then
    /// regenerates the artifacts so they reference the images by those digests. Several targets
    /// apply the files on disk, which were written before the images existed. Failing to store
    /// the digests is only a warning: this run's artifacts still pin them, and later runs fall
    /// back to the tag.
    /// </summary>
    public async Task RecordPublishedImagesAsync(AspireManifest manifest, CancellationToken ct = default)
    {
        if (!Config.PublishedImages.HasChanges)
        {
            return;
        }

        try
        {
            await PublishedImageStore.SaveAsync(State, Config.PublishedImages, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Reporter.Warn($"Could not record published image digests in state ({State.Backend.Description}): {ex.Message}");
        }

        await RecordReleaseAsync(ReleaseKind.Publish, ReleaseOutcome.Succeeded, manifest, builtThisRun: true, ct: ct);
        await Target.GenerateAsync(manifest, Config, OutputDirectory, ct);
    }

    /// <summary>
    /// Adds a record to the environment's release history (<see cref="ReleaseLog"/>). Never
    /// fails the run: a record that can't be written is a warning.
    /// </summary>
    /// <param name="manifest">The manifest whose built images the release covers; null for a rollback.</param>
    /// <param name="builtThisRun">
    /// True when this run built the images, so the commit is the one being built (a CI variable or a
    /// clean git HEAD). Otherwise the commit comes from the image tag or the history, never from
    /// the working tree, which may be checked out at another commit than the images came from.
    /// </param>
    /// <param name="commit">The commit, when the caller already knows it.</param>
    /// <param name="version">
    /// The application version, when the caller already knows it. Otherwise
    /// <c>DEPLOYIFY_APP_VERSION</c>, else the git tag being built (<paramref name="builtThisRun"/>) or the
    /// version recorded for the image tag in the history.
    /// </param>
    /// <summary>The clock deploys are recorded by; replaced in tests.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public async Task RecordReleaseAsync(ReleaseKind kind, ReleaseOutcome outcome, AspireManifest? manifest,
        bool builtThisRun = false, string? commit = null, string? fromEnvironment = null, string? rolloutId = null,
        string? summary = null, string? version = null, CancellationToken ct = default)
    {
        // Any deploy, promotion or rollback restarts an environment's TTL, failed ones too: they
        // may have left something running.
        if (kind is ReleaseKind.Deploy or ReleaseKind.Promote or ReleaseKind.Rollback)
        {
            try
            {
                await EnvironmentExpiry.TouchAsync(State, Config, EnvName, Clock.GetUtcNow(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Reporter.Warn($"Could not record the deploy for the environment's Ttl: {ex.Message}");
            }
        }

        // A successful deploy is what drift checks compare the live state against, whether or not
        // the history is kept.
        var recordBaseline = kind == ReleaseKind.Deploy && outcome == ReleaseOutcome.Succeeded && manifest is not null;
        var historyOff = ReleaseRecorder.IsDisabled(State);

        // History off: skip the commit lookup (git, or reading the history) too.
        if (historyOff && !recordBaseline)
        {
            return;
        }

        var images = manifest is null ? [] : ReleaseRecorder.Images(manifest, Config);
        var tag = images.Count > 0 ? Config.ImageTag : null;
        commit ??= images.Count == 0 || historyOff ? null
            : builtThisRun ? await ReleaseRecorder.CommitBeingBuiltAsync(AppHostDirectory, ct)
            : await ReleaseRecorder.CommitOfTagAsync(State, tag, ct);
        version ??= images.Count == 0 ? null
            : AppVersion.FromVariable() is { } named ? named
            : builtThisRun ? await ReleaseRecorder.VersionBeingBuiltAsync(AppHostDirectory, ct)
            : historyOff ? null
            : await ReleaseRecorder.VersionOfTagAsync(State, tag, ct);

        var record = ReleaseRecorder.Create(kind, EnvName, outcome) with
        {
            Images = images,
            Tag = tag,
            Commit = commit,
            Version = version,
            FromEnvironment = fromEnvironment,
            RolloutId = string.IsNullOrEmpty(rolloutId) ? null : rolloutId,
            Summary = summary
        };

        if (recordBaseline)
        {
            DeployedBaseline? baseline = null;
            try
            {
                baseline = DeployedBaseline.From(record, manifest!, Config, TargetType.Value, releaseStored: !historyOff);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Like the history: what happened on the target stands, so this is only a warning.
                Reporter.Warn($"Could not record what was deployed for drift checks: {ex.Message}");
            }

            if (baseline is not null)
            {
                await DeployedBaselineStore.SaveAsync(State, baseline, Reporter.Warn, ct);
            }
        }

        if (historyOff)
        {
            return;
        }

        await ReleaseRecorder.AppendAsync(State, record, Reporter.Warn, ct);
    }

    /// <summary>
    /// Human-readable address/location for the active target, e.g. the Nomad address,
    /// Kubernetes context, AWS region, or ACA location. Used in status lines.
    /// </summary>
    public string DisplayAddress
    {
        get
        {
            var key = Config.Target.Value switch
            {
                DeploymentTargetType.Names.Nomad => "nomad",
                DeploymentTargetType.Names.Kubernetes or DeploymentTargetType.Names.Helm => "kubernetes",
                DeploymentTargetType.Names.Compose => "compose",
                DeploymentTargetType.Names.AwsEcs => "ecs",
                DeploymentTargetType.Names.AzureContainerApps => "aca",
                DeploymentTargetType.Names.NomadConsul => "nomadconsul",
                DeploymentTargetType.Names.ArgoCd or DeploymentTargetType.Names.Flux => "gitops",
                DeploymentTargetType.Names.OvhCloud => "ovhcloud",
                DeploymentTargetType.Names.Iis => "iis",
                DeploymentTargetType.Names.CloudRun => "cloudrun",
                DeploymentTargetType.Names.Host => "host",
                DeploymentTargetType.Names.OpenShift => "openshift",
                _ => Config.Target.ToString().ToLower()
            };
            if (!Config.TargetConfig.TryGetValue(key, out var raw) ||
                raw is not System.Text.Json.JsonElement el)
            {
                return "-";
            }

            return Config.Target.Value switch
            {
                DeploymentTargetType.Names.Nomad =>
                    el.TryGetProperty("address", out var a) ? a.GetString() ?? "(NOMAD_ADDR)" : "(NOMAD_ADDR)",
                DeploymentTargetType.Names.Kubernetes or DeploymentTargetType.Names.Helm =>
                    el.TryGetProperty("context", out var c) ? c.GetString() ?? "(current)" : "(current)",
                DeploymentTargetType.Names.Compose =>
                    el.TryGetProperty("projectName", out var p) ? p.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.AwsEcs =>
                    el.TryGetProperty("region", out var r) ? r.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.AzureContainerApps =>
                    el.TryGetProperty("location", out var l) ? l.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.NomadConsul =>
                    Setting(el, "nomad", "address") ?? Setting(el, "nomadAddress") ?? "(NOMAD_ADDR)",
                DeploymentTargetType.Names.ArgoCd or DeploymentTargetType.Names.Flux =>
                    el.TryGetProperty("repoUrl", out var g) ? g.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.OvhCloud =>
                    el.TryGetProperty("clusterId", out var k) || el.TryGetProperty("ClusterId", out k) ? k.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.Iis =>
                    el.TryGetProperty("host", out var h) || el.TryGetProperty("Host", out h) ? h.GetString() ?? "localhost" : "localhost",
                DeploymentTargetType.Names.CloudRun =>
                    el.TryGetProperty("region", out var cr) || el.TryGetProperty("Region", out cr) ? cr.GetString() ?? "-" : "-",
                DeploymentTargetType.Names.Host => HostList(el),
                DeploymentTargetType.Names.OpenShift =>
                    el.TryGetProperty("server", out var os) || el.TryGetProperty("Server", out os) ? os.GetString() ?? "(kubeconfig)" : "(kubeconfig)",
                _ => "-"
            };
        }
    }

    /// <summary>The host target's hosts, comma-separated, or "localhost" when it deploys to this machine.</summary>
    /// <summary>The string at <paramref name="path"/> in <paramref name="el"/>, its names matched in any case.</summary>
    private static string? Setting(System.Text.Json.JsonElement el, params string[] path)
    {
        foreach (var name in path)
        {
            if (el.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }

            var match = el.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (match.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined)
            {
                return null;
            }

            el = match.Value;
        }

        return el.ValueKind == System.Text.Json.JsonValueKind.String ? el.GetString() : null;
    }

    private static string HostList(System.Text.Json.JsonElement el)
        => (el.TryGetProperty("hosts", out var h) || el.TryGetProperty("Hosts", out h)) && h.ValueKind == System.Text.Json.JsonValueKind.Array &&
           h.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()).ToList() is { Count: > 0 } hosts
            ? string.Join(", ", hosts)
            : "localhost";

    /// <summary>
    /// Loads the manifest. With <see cref="ManifestPath"/> set, reads that file. Otherwise loads
    /// manifest.json from the output directory, generating it from the AppHost project when it
    /// is missing or stale. Returns null and reports an error on failure.
    /// </summary>
    public async Task<AspireManifest?> LoadManifestAsync(CancellationToken ct = default)
    {
        var reader = GetRequiredService<IManifestReader>();
        try
        {
            AspireManifest manifest;
            if (ManifestPath is not null)
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(ManifestPath))!;
                manifest = (await reader.ReadAsync(ManifestPath, ct))
                    .WithProjectPathsRelativeTo(directory)
                    .WithBuildPathsRelativeTo(directory)
                    .WithBindMountsRelativeTo(directory)
                    .WithContainerFilesRelativeTo(directory)
                    .WithAzureModules(directory);
            }
            else
            {
                var path = Path.Combine(OutputDirectory, "manifest.json");
                if (!File.Exists(path) || IsManifestStale(path, AppHostDirectory))
                {
                    path = await reader.GenerateAsync(AppHostDirectory, OutputDirectory, ct);
                }

                manifest = (await reader.ReadAsync(path, ct))
                    .WithBuildPathsRelativeTo(Path.GetDirectoryName(Path.GetFullPath(path))!)
                    .WithBindMountsRelativeTo(Path.GetDirectoryName(Path.GetFullPath(path))!)
                    .WithContainerFilesRelativeTo(Path.GetDirectoryName(Path.GetFullPath(path))!)
                    .WithAzureModules(Path.GetDirectoryName(Path.GetFullPath(path))!);
            }

            manifest = manifest
                .WithDashboardIfEnabled(Config)
                .WithDaprIfEnabled(Config)
                .WithTargetSettings()
                .WithDashboardTelemetry(Config)
                .WithInferredReferences()
                .WithJobs(Config);
            Jobs = JobPlan.Build(manifest, Config);

            ManifestAudit = Deployments.ManifestAudit.Run(manifest, Config.IgnoreResources, Target.AdditionalResourceTypes);
            ManifestAudit = await Deployments.ManifestAudit.CheckParametersAsync(
                ManifestAudit, manifest, ParameterResolution.For(Config), ct);
            ManifestAudit = Deployments.ManifestAudit.CheckJobs(ManifestAudit, Jobs, Target);
            Deployments.ManifestAudit.Report(ManifestAudit, Reporter);
            ContainerFiles.Report(manifest, Target.SupportsContainerFiles, Target.DisplayName, Reporter);
            return manifest;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Reporter.Error(ManifestPath is null
                ? $"Could not load manifest: {ex.Message} Run 'deployify generate' first, or point --project-path at your AppHost .csproj."
                : $"Could not load manifest '{ManifestPath}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// True when the AppHost has changed since manifest.json was written, so the manifest
    /// has to be regenerated. Only applies when the AppHost directory actually contains a
    /// project file; a hand-placed manifest without an AppHost is always used as-is.
    /// </summary>
    private static bool IsManifestStale(string manifestPath, string appHostDirectory)
    {
        if (!System.IO.Directory.Exists(appHostDirectory) ||
            System.IO.Directory.GetFiles(appHostDirectory, "*.csproj", SearchOption.TopDirectoryOnly).Length == 0)
        {
            return false;
        }

        var manifestTime = File.GetLastWriteTimeUtc(manifestPath);
        var sources = System.IO.Directory.EnumerateFiles(appHostDirectory, "*.*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(f).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase));
        return sources.Any(f => File.GetLastWriteTimeUtc(f) > manifestTime);
    }

    private T GetRequiredService<T>() where T : class
        => Services.GetService(typeof(T)) as T
           ?? throw new InvalidOperationException($"No service of type {typeof(T).Name} is registered.");
}
