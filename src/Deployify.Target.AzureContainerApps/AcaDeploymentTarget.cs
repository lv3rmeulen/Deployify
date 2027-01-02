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
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// IDeploymentTarget implementation for Azure Container Apps.
///
/// Output structure:
///   {outputDir}/
///     {service}.containerapp.json    ← Container App ARM/YAML spec
///
/// Apply strategy:
///   1. Write app specs to disk (PlanAsync)
///   2. Deploy via `az containerapp create/update --yaml` (ApplyAsync)
///
/// Requires the Azure CLI to be installed and logged in.
/// </summary>
public sealed partial class AcaDeploymentTarget(
    IPublisher publisher,
    ILogger<AcaDeploymentTarget> logger)
    : IDeploymentTarget, ISecretStoreProvider, IRolloutTarget, ITrafficShiftingTarget, IResourceLifecycle, IServiceLogSource
{
    private readonly AcaManifestGenerator _generator = new();

    // ── Secrets ───────────────────────────────────────────────────────────────

    public IReadOnlyCollection<SecretBackendType> SupportedSecretBackends { get; } = [SecretBackendType.KeyVault];

    public ISecretStore CreateSecretStore(EnvironmentConfig config, ILogger storeLogger)
    {
        var cfg = GetConfig(config);
        var keyVault = config.Secrets.KeyVault;
        // Values stored under the earlier default prefix are carried over until this one holds them.
        return new KeyVaultSecretStore(
            new AzureCliKeyVaultClient(cfg.SubscriptionId), KeyVaultSecrets.VaultName(keyVault), AcaKeyVault.Prefix(keyVault, cfg),
            AcaKeyVault.EarlierPrefix(keyVault, cfg));
    }

    /// <summary>
    /// Key Vault backend: writes an app's secret env vars to Key Vault before the app is
    /// deployed, and records where they went, with the version, which the deployed spec pins
    /// (see <c>PinSecretsAsync</c>). Returns true when an existing secret changed.
    /// </summary>
    internal static async Task<bool> SyncSecretsAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig cfg, IKeyVaultClient client, CancellationToken ct)
    {
        if (config.Secrets.Backend != SecretBackendType.KeyVault || app.SecretEnv.Count == 0)
        {
            return false;
        }

        var keyVault = config.Secrets.KeyVault;
        var vaultName = KeyVaultSecrets.VaultName(keyVault);
        var names = AcaManifestGenerator.SecretNames(app);
        var tags = new Dictionary<string, string>
        {
            [KeyVaultSecrets.StoreTag] = AcaKeyVault.Prefix(keyVault, cfg),
            [KeyVaultSecrets.AppTag] = app.Name
        };
        var changed = false;
        foreach (var (key, value) in app.SecretEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var name = AcaKeyVault.AppSecretName(keyVault, cfg, app.Name, names[key]);
            var (version, written, existed) = await KeyVaultSecrets.SetIfChangedAsync(
                client, vaultName, name, new SensitiveValue(value.ToString()), tags, ct);
            changed |= written && existed;
            config.Secrets.References[$"{app.Name}/{key}"] = new SecretReference
            {
                Backend = SecretBackendType.KeyVault,
                Location = KeyVaultSecrets.SecretUrl(keyVault, name),
                Version = version
            };
        }

        return changed;
    }

    public DeploymentTargetType TargetType => DeploymentTargetType.AzureContainerApps;
    public string DisplayName => "Azure Container Apps";

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(
        EnvironmentConfig config, CancellationToken ct = default)
    {
        if (!await AcaCliClient.IsAvailableAsync(ct))
        {
            return (false, "Azure CLI ('az') not found on PATH. Install it from https://aka.ms/install-azure-cli");
        }

        var cfg = GetConfig(config);
        var client = Client(cfg);
        return await client.PingAsync(ct);
    }

    // ── Generate ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<string>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = await ConfigWithSubscriptionAsync(config, ct);
        WarnWithoutSubscription(cfg, "The generated specs have no properties.environmentId");
        var apps = await AppsAsync(manifest, config, cfg, ct);
        CheckVolumes(apps, cfg);
        CheckEnvironments(manifest, config);
        CheckDapr(apps);
        CheckSettings(apps, manifest, cfg);
        CheckNetwork(cfg);
        CheckAzureModules(AcaAzureModules.Read(manifest, config.IgnoreResources));
        WarnAboutExpress(manifest, config.IgnoreResources);
        var components = LoadDaprComponents(apps, config, cfg);
        var paths = new List<string>();
        foreach (var app in apps)
        {
            paths.Add(await _generator.WriteAppSpecAsync(app, config, cfg, outputDirectory, ct));
        }

        paths.AddRange(await WriteDaprComponentsAsync(components, outputDirectory, ct));

        return paths;
    }

    // ── Validate ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = await ConfigWithSubscriptionAsync(config, ct);
        var withoutSubscription = string.IsNullOrWhiteSpace(cfg.SubscriptionId);
        WarnWithoutSubscription(cfg, "The specs have no properties.environmentId, so it isn't checked");
        var apps = await AppsAsync(manifest, config, cfg, ct);
        var results = new List<ValidationResult>();
        var client = Client(cfg);

        foreach (var app in apps)
        {
            var path = await _generator.WriteAppSpecAsync(app, config, cfg, outputDirectory, ct);
            var errors = (await client.ValidateAppSpecAsync(path, ct, requireEnvironmentId: !withoutSubscription)).ToList();
            if (app.Volumes.Count > 0 && AcaManifestGenerator.VolumeProblem([app], cfg) is { } problem)
            {
                errors.Add(problem);
            }

            if (app.SettingsProblem is not null)
            {
                errors.Add(app.SettingsProblem);
            }

            if (app.DaprProblem is not null)
            {
                errors.Add(app.DaprProblem);
            }

            results.Add(new ValidationResult { ArtifactName = path, Errors = errors });
        }

        if (EnvironmentsProblem(manifest, config.IgnoreResources) is { } environmentsProblem)
        {
            results.Add(new ValidationResult { ArtifactName = "aca", Errors = [environmentsProblem] });
        }

        if (AcaNetwork.SettingsProblem(cfg) is { } networkProblem)
        {
            results.Add(new ValidationResult { ArtifactName = "aca", Errors = [networkProblem] });
        }

        try
        {
            LoadDaprComponents(apps, config, cfg);
        }
        catch (InvalidOperationException ex)
        {
            results.Add(new ValidationResult { ArtifactName = config.Dapr.ComponentsPath!, Errors = [ex.Message] });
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
        var cfg = await ConfigWithSubscriptionAsync(config, ct);
        var apps = await AppsAsync(manifest, config, cfg, ct);
        CheckVolumes(apps, cfg);
        CheckEnvironments(manifest, config);
        CheckDapr(apps);
        CheckSettings(apps, manifest, cfg);
        CheckNetwork(cfg);
        CheckAzureModules(AcaAzureModules.Read(manifest, config.IgnoreResources));
        WarnAboutExpress(manifest, config.IgnoreResources);
        LoadDaprComponents(apps, config, cfg);

        // Write specs to disk — apply reads these
        foreach (var app in apps)
        {
            await _generator.WriteAppSpecAsync(app, config, cfg, outputDirectory, ct);
        }

        var client = Client(cfg);
        string? mismatch = null;
        try
        {
            var environment = await client.GetEnvironmentAsync(ct);
            mismatch = environment is null ? null : AcaNetwork.Mismatch(cfg, environment);
            if (environment is null)
            {
                logger.LogInformation(
                    "Container Apps environment {Environment} doesn't exist yet; apply creates it in {Location}, with resource group {Group} " +
                    "and Log Analytics workspace {Workspace} if those are missing too, as it does a storage account for volumes. Publish does the same for " +
                    "the container registry.",
                    cfg.EnvironmentName, cfg.Location, cfg.ResourceGroup, cfg.LogAnalyticsWorkspaceName);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Could not look up the Container Apps environment: {Message}", ex.Message);
        }

        if (mismatch is not null)
        {
            throw new InvalidOperationException(mismatch);
        }

        // From the diff, so plan and diff can't disagree.
        return PlanResult.FromDiff([.. await AzureDiffAsync(manifest, config, cfg, ct), .. await DiffAsync(apps, config, cfg, client, ct)]);
    }

    /// <summary>
    /// The target config, with the subscription filled in from <c>az account show</c> when it isn't set:
    /// the app spec's environment ID needs it, and the spec hash diff compares depends on that ID.
    /// </summary>
    private async Task<AcaTargetConfig> ConfigWithSubscriptionAsync(EnvironmentConfig config, CancellationToken ct)
    {
        var cfg = GetConfig(config);
        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            cfg.SubscriptionId = await Client(cfg).GetCurrentSubscriptionAsync(ct) ?? string.Empty;
        }

        return cfg;
    }

    /// <summary>
    /// When neither the config nor <c>az account show</c> names a subscription (no Azure CLI, or not signed in):
    /// the environment ID can't be written into the specs.
    /// </summary>
    private void WarnWithoutSubscription(AcaTargetConfig cfg, string consequence)
    {
        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            logger.LogWarning(
                "{Consequence}: subscriptionId isn't set and the Azure CLI names no current subscription (is it installed and " +
                "signed in?). Set aca.subscriptionId, or run 'az login'.", consequence);
        }
    }

    // ── Apply ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var apps = await AppsAsync(manifest, config, cfg, ct);
        var client = Client(cfg);
        var results = new List<DeploymentResult>();

        foreach (var app in apps)
        {
            results.Add(await ApplyOneAsync(app, config, cfg, client, outputDirectory, ct));
        }

        await BindCustomDomainsAsync(apps.Where(a => results.Any(r => r.Success && r.ServiceName == a.Name)), cfg, client, ct);

        return results;
    }

    private async Task<DeploymentResult> ApplyOneAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig cfg, AcaCliClient client, string outputDirectory,
        CancellationToken ct, string? specPathOverride = null, bool candidate = false)
    {
        var specPath = specPathOverride ?? Path.Combine(outputDirectory, $"{app.Name}.containerapp.json");
        if (!File.Exists(specPath))
        {
            return new DeploymentResult
            {
                ServiceName = app.Name,
                Success = false,
                Error = $"App spec not found: {specPath}. Run 'deployify plan' first."
            };
        }

        try
        {
            await EnsureEnvironmentAsync(cfg, client, ct);
            await EnsureVolumesAsync(app, cfg, client, ct);
            var componentsChanged = await EnsureDaprComponentsAsync(app, config, cfg, client, ct);
            var revisionBefore = await RevisionBeforeDaprChangeAsync(app, componentsChanged, cfg, client, ct);
            await RemoveFormerJobAsync(app, cfg, client, ct);

            // Secrets first: a new revision reads its Key Vault references when it starts.
            await SyncSecretsAsync(app, config, cfg, KeyVaultClientFactory(cfg.SubscriptionId), ct);
            // Recorded on the app, so diff can tell a changed spec from one deployed already. A candidate's
            // spec only pins the traffic, which the hash leaves out: it's the generated spec's hash.
            var basePath = Path.Combine(outputDirectory, $"{app.Name}.containerapp.json");
            var specHash = AcaFingerprint.Spec(await File.ReadAllTextAsync(File.Exists(basePath) ? basePath : specPath, ct));

            // A system-assigned identity must exist, with access, before the app pulls or reads a secret with it.
            var granted = await EnsureSystemIdentityAsync(app, config, cfg, client, File.Exists(basePath) ? basePath : specPath, job: false, ct);

            // Each revision gets the secret versions it was deployed with: a changed secret makes a new
            // revision, and the revisions before it keep theirs (see PinSecretsAsync).
            var pinned = await PinSecretsAsync(app, config, specPath, ct);
            string resourceId;
            try
            {
                resourceId = await DeployGrantedAsync(app.Name, granted,
                    () => client.DeployAppAsync(pinned ?? specPath, app.Name, specHash, ct, keepDapr: candidate), ct);
            }
            finally
            {
                if (pinned is not null)
                {
                    File.Delete(pinned);
                }
            }

            logger.LogInformation("Deployed Container App '{Name}' → {Id}", app.Name, resourceId);
            await EnsureDataProtectionAsync(app, specPath, client, ct);
            await RestartForDaprAsync(app, revisionBefore, client, ct);

            return new DeploymentResult
            {
                ServiceName = app.Name,
                DeploymentId = resourceId,
                Success = true
            };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to deploy Container App '{Name}'.", app.Name);
            return new DeploymentResult
            {
                ServiceName = app.Name,
                Success = false,
                Error = ex.Message
            };
        }
    }

    /// <summary>The services that were warned about for customizations that are left out.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _leftOut = new(StringComparer.Ordinal);

    /// <summary>
    /// Stops plan and generate when a service's settings can't be deployed, and warns about settings for a service
    /// that isn't in the manifest, most likely a typo.
    /// </summary>
    private void CheckSettings(IReadOnlyList<AcaApp> apps, AspireManifest manifest, AcaTargetConfig cfg)
    {
        foreach (var (name, resource) in manifest.Resources)
        {
            // The probes of WithHttpProbe get to the app another way.
            var left = (AspireContainerApp.Read(resource)?.Left ?? [])
                .Where(p => p != "container.probes" || resource.Annotations?.ContainsKey(TargetSettings.Annotation(ResourceProbe.ManifestKey)) != true).ToList();
            if (left.Count > 0 && _leftOut.TryAdd(name, true))
            {
                logger.LogWarning(
                    "The AppHost customizes {Service} with PublishAsAzureContainerApp, and Deployify can't take over {Properties}. Set what you need of it with " +
                    "WithDeployifyContainerApp in the AppHost, or in aca.services.{Service}.", name, string.Join(", ", left), name);
            }
        }

        foreach (var name in (cfg.Services?.Keys ?? Enumerable.Empty<string>()).Where(n => !manifest.Resources.ContainsKey(n)).Order(StringComparer.Ordinal))
        {
            logger.LogWarning("aca.services.{Service} is ignored: there is no resource named {Service} in the AppHost.", name, name);
        }

        if (apps.FirstOrDefault(a => a.SettingsProblem is not null) is { } app)
        {
            throw new InvalidOperationException(app.SettingsProblem);
        }
    }

    /// <summary>Stops plan and generate when the network settings of the Container Apps environment can't work.</summary>
    private static void CheckNetwork(AcaTargetConfig cfg)
    {
        if (AcaNetwork.SettingsProblem(cfg) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }
    }

    /// <summary>
    /// Stops plan and generate when the apps' volumes can't be deployed as configured (see
    /// <see cref="AcaManifestGenerator.VolumeProblem"/>), and warns about bind mounts, which are left out.
    /// </summary>
    private void CheckVolumes(IReadOnlyList<AcaApp> apps, AcaTargetConfig cfg)
    {
        foreach (var app in apps.Where(a => a.HasBindMounts))
        {
            logger.LogWarning(
                "{Service} has bind mounts, which name files on this machine that a Container App can't reach; they are left out. " +
                "Use a volume, or build the files into the image.", app.Name);
        }

        if (AcaManifestGenerator.VolumeProblem(apps, cfg) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }
    }

    /// <summary>Shares this process has made ready, by environment and storage name, and the storage account they are in.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _volumes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Before an app with volumes is deployed: refuses them as <see cref="AcaTargetConfig.Volumes"/> says,
    /// or, with Azure Files, makes each share ready, once per process.
    /// </summary>
    private async Task EnsureVolumesAsync(AcaApp app, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        if (app.Volumes.Count == 0)
        {
            return;
        }

        if (AcaManifestGenerator.VolumeProblem([app], cfg) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        if (cfg.Volumes != AcaVolumeMode.AzureFiles)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            // Part of the storage account's name, when Deployify chooses that.
            cfg.SubscriptionId = await client.GetCurrentSubscriptionAsync(ct) ?? string.Empty;
        }

        await EnsureOnceAsync($"{cfg.SubscriptionId}/{AcaVolumes.Account(cfg)}", () => client.EnsureStorageAccountAsync(ct));
        foreach (var volume in app.Volumes)
        {
            var share = AcaVolumes.ShareName(cfg, volume);
            var storageName = AcaVolumes.StorageName(cfg, volume);
            var key = $"{cfg.SubscriptionId}/{cfg.ResourceGroup}/{cfg.EnvironmentName}/{storageName}";
            await EnsureOnceAsync(key, () => client.EnsureVolumeAsync(share, storageName, volume.ReadOnly, ct));
        }

        async Task EnsureOnceAsync(string key, Func<Task> make)
        {
            var ensure = _volumes.GetOrAdd(key, _ => make());
            try
            {
                await ensure;
            }
            catch
            {
                _volumes.TryRemove(new KeyValuePair<string, Task>(key, ensure));
                throw;
            }
        }
    }

    /// <summary>How many of an app's newest revisions keep their secrets, so a rollback can copy them.</summary>
    internal const int RevisionsKeepingSecrets = 5;

    /// <summary>
    /// With the Key Vault backend: a temp copy of the spec in which each secret is pinned to the Key Vault
    /// version <see cref="SyncSecretsAsync"/> recorded, under a name of its own
    /// (<c>connectionstrings--db-1a2b3c4d</c>), and the env vars refer to those names. A changed secret
    /// is then a changed template, which makes a new revision; a candidate runs the new value next to the
    /// stable revision, which keeps the old one: the deploy keeps the secrets of recent revisions
    /// (<see cref="AcaCliClient.GetSecretsToKeepAsync"/>). Null when there is nothing to pin.
    /// </summary>
    private static async Task<string?> PinSecretsAsync(
        AcaApp app, EnvironmentConfig config, string specPath, CancellationToken ct)
    {
        if (config.Secrets.Backend != SecretBackendType.KeyVault || app.SecretEnv.Count == 0)
        {
            return null;
        }

        var root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct))!.AsObject();
        if (root["properties"]?["configuration"]?["secrets"] is not System.Text.Json.Nodes.JsonArray secrets)
        {
            return null;
        }

        var names = AcaManifestGenerator.SecretNames(app);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, name) in names)
        {
            if (!config.Secrets.References.TryGetValue($"{app.Name}/{key}", out var reference) ||
                string.IsNullOrEmpty(reference.Version) ||
                secrets.OfType<System.Text.Json.Nodes.JsonObject>().FirstOrDefault(s => s["name"]?.GetValue<string>() == name) is not { } secret)
            {
                continue;
            }

            var pinnedName = $"{name}-{reference.Version[..Math.Min(8, reference.Version.Length)].ToLowerInvariant()}";
            secret["name"] = pinnedName;
            secret["keyVaultUrl"] = $"{secret["keyVaultUrl"]!.GetValue<string>().TrimEnd('/')}/{reference.Version}";
            renamed[name] = pinnedName;
        }

        if (root["properties"]?["template"]?["containers"] is System.Text.Json.Nodes.JsonArray containers)
        {
            foreach (var env in containers.SelectMany(c => c?["env"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>())
            {
                if (env["secretRef"]?.GetValue<string>() is { } secretRef && renamed.TryGetValue(secretRef, out var pinnedName))
                {
                    env["secretRef"] = pinnedName;
                }
            }
        }

        var path = Path.Combine(Path.GetTempPath(), $"deployify-{app.Name}-{Guid.NewGuid():N}.containerapp.json");
        await File.WriteAllTextAsync(path, root.ToJsonString(), new System.Text.UTF8Encoding(false), ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    /// <summary>Environments this process has made sure of, by subscription, resource group and name.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _environments = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Creates the resource group, Log Analytics workspace and Container Apps environment when
    /// they're missing, once per process; a failure is retried on the next deploy.
    /// </summary>
    private async Task EnsureEnvironmentAsync(AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        var key = $"{cfg.SubscriptionId}/{cfg.ResourceGroup}/{cfg.EnvironmentName}";
        var ensure = _environments.GetOrAdd(key, _ => client.EnsureEnvironmentAsync(ct));
        try
        {
            await ensure;
        }
        catch
        {
            _environments.TryRemove(new KeyValuePair<string, Task>(key, ensure));
            throw;
        }
    }

    // ── Rollout (health-gated apply) ──────────────────────────────────────────

    /// <summary>Process runner for the az CLI; tests swap in a fake.</summary>
    internal Deployify.Core.Processes.IProcessRunner? Runner { get; init; }

    private AcaCliClient Client(AcaTargetConfig cfg) => new(cfg, logger, Runner);

    /// <summary>The console log stream of each replica of the app's latest ready revision.</summary>
    public async IAsyncEnumerable<ServiceLogLine> ReadLogsAsync(
        EnvironmentConfig config, ServiceLogQuery query,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!await AcaCliClient.IsAvailableAsync(Runner ?? Deployify.Core.Processes.ProcessRunner.Default, ct))
        {
            throw new ServiceLogsException("Reading logs on Azure Container Apps needs the Azure CLI (az) on PATH.");
        }

        await foreach (var line in AcaLogs.ReadAsync(Client(GetConfig(config)), query, ct))
        {
            yield return line;
        }
    }

    /// <summary>Creates Key Vault clients (by subscription); replaceable in tests.</summary>
    internal Func<string, IKeyVaultClient> KeyVaultClientFactory { get; init; } =
        subscription => new AzureCliKeyVaultClient(subscription);

    private const string KeyVaultVersionsKey = "keyVaultVersions";

    /// <summary>
    /// Records the revision that serves traffic now (the latest ready one) and, with the Key
    /// Vault backend, the version of each of the app's secrets: versions only, never values.
    /// </summary>
    public async Task<ServiceSnapshot> CaptureAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var app = await Client(cfg).GetAppAsync(service, ct);
        var revision = app?.LatestReadyRevision ?? app?.LatestRevision;
        if (app is null || revision is null)
        {
            return new ServiceSnapshot { ServiceName = service, Existed = app is not null };
        }

        var data = new Dictionary<string, string>();
        if (await CaptureKeyVaultVersionsAsync(manifest, config, cfg, service, ct) is { } versions)
        {
            data[KeyVaultVersionsKey] = versions;
        }

        return new ServiceSnapshot { ServiceName = service, Existed = true, Revision = revision, Data = data };
    }

    private async Task<string?> CaptureKeyVaultVersionsAsync(
        AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, string service, CancellationToken ct)
    {
        if (config.Secrets.Backend != SecretBackendType.KeyVault)
        {
            return null;
        }

        var app = (await AppsAsync(manifest, config, cfg, ct)).FirstOrDefault(a => a.Name == service);
        if (app is null || app.SecretEnv.Count == 0)
        {
            return null;
        }

        var keyVault = config.Secrets.KeyVault;
        var vaultName = KeyVaultSecrets.VaultName(keyVault);
        var client = KeyVaultClientFactory(cfg.SubscriptionId);
        var names = AcaManifestGenerator.SecretNames(app);
        var versions = new Dictionary<string, string>();
        try
        {
            foreach (var key in app.SecretEnv.Keys)
            {
                var name = AcaKeyVault.AppSecretName(keyVault, cfg, app.Name, names[key]);
                if (await client.GetSecretAsync(vaultName, name, ct) is { } secret)
                {
                    versions[name] = secret.Version;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not read the Key Vault secrets of {Name} ({Message}); a rollback will not restore them.",
                service, ex.Message);
            return null;
        }

        return versions.Count == 0 ? null : JsonSerializer.Serialize(versions);
    }

    /// <summary>
    /// Writes each captured secret version back as the newest version, since apps reference
    /// secrets without a version. Returns true when anything was written.
    /// </summary>
    private async Task<bool> RestoreKeyVaultVersionsAsync(
        EnvironmentConfig config, AcaTargetConfig cfg, ServiceSnapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Data.TryGetValue(KeyVaultVersionsKey, out var raw))
        {
            return false;
        }

        var versions = JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? new Dictionary<string, string>();
        var keyVault = config.Secrets.KeyVault;
        var vaultName = KeyVaultSecrets.VaultName(keyVault);
        var client = KeyVaultClientFactory(cfg.SubscriptionId);
        var tags = new Dictionary<string, string>
        {
            [KeyVaultSecrets.StoreTag] = AcaKeyVault.Prefix(keyVault, cfg),
            [KeyVaultSecrets.AppTag] = snapshot.ServiceName
        };

        var changed = false;
        var mine = AcaKeyVault.Prefix(keyVault, cfg) + "-";
        foreach (var (name, version) in versions)
        {
            // A snapshot from before the default prefix changed names secrets that other environments
            // may still read; going back to it must not write them.
            if (!name.StartsWith(mine, StringComparison.Ordinal))
            {
                logger.LogWarning("Not restoring Key Vault secret {Name}: it isn't under this environment's prefix {Prefix}.",
                    name, mine.TrimEnd('-'));
                continue;
            }

            var current = await client.GetSecretAsync(vaultName, name, ct);
            if (current?.Version == version)
            {
                continue;
            }

            var old = await client.GetSecretVersionAsync(vaultName, name, version, ct)
                      ?? throw new InvalidOperationException($"Key Vault secret {name} no longer has version {version}.");
            await client.SetSecretAsync(vaultName, name, old.Value.Reveal(), tags, ct);
            logger.LogInformation("Restored Key Vault secret {Name} to version {Version}'s value.", name, version);
            changed = true;
        }

        return changed;
    }

    public async Task<AppliedRevision> ApplyServiceAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var app = (await AppsAsync(manifest, config, cfg, ct)).FirstOrDefault(a => a.Name == service);
        if (app is null)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "not a Container App in this manifest" };
        }

        var client = Client(cfg);
        var specPath = Path.Combine(outputDirectory, $"{service}.containerapp.json");
        var warm = File.Exists(specPath) ? await WithReplicaAsync(app, specPath, service, ct) : null;
        DeploymentResult result;
        try
        {
            result = await ApplyOneAsync(app, config, cfg, client, outputDirectory, ct, warm);
        }
        finally
        {
            if (warm is not null)
            {
                File.Delete(warm);
            }
        }

        if (!result.Success)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = result.Error };
        }

        // `containerapp update` waits for the revision to be created, so the app names it now.
        var status = await client.GetAppAsync(service, ct);
        if (status?.LatestRevision is not { } latest)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "Azure reported no revision after the deploy" };
        }

        _mustRun[latest] = true;
        if (warm is not null)
        {
            _scaleBack[service] = (app, outputDirectory);
        }

        return new AppliedRevision { ServiceName = service, Success = true, Revision = latest };
    }

    /// <summary>
    /// Revisions this process deployed for a health gate, which must show a running replica before
    /// they count as healthy. A revision a rollback put back ran before, so scaled to zero is fine there.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _mustRun = new(StringComparer.Ordinal);

    /// <summary>
    /// Apps that may scale to zero, deployed with one replica so that the health gate sees one run:
    /// their own spec goes out again once the rollout succeeded (<see cref="CompleteAsync"/>, or
    /// <see cref="FinishAsync"/> after a canary or blue-green).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (AcaApp App, string OutputDirectory)> _scaleBack = new(StringComparer.Ordinal);

    /// <summary>
    /// A temp copy of <paramref name="specPath"/> with at least one replica, for an app that may scale to
    /// zero; null for one that keeps a replica anyway. Without it a new revision that gets no requests may
    /// never start a replica, and the health gate could only guess.
    /// </summary>
    private static async Task<string?> WithReplicaAsync(AcaApp app, string specPath, string service, CancellationToken ct)
    {
        if (app.MinReplicas >= 1 || app.MaxReplicas < 1)
        {
            return null;
        }

        var root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct))!.AsObject();
        if (root["properties"]?["template"]?["scale"] is not System.Text.Json.Nodes.JsonObject scale)
        {
            return null;
        }

        scale["minReplicas"] = 1;
        return await WriteTempSpecAsync(root, service, ct);
    }

    private static async Task<string> WriteTempSpecAsync(System.Text.Json.Nodes.JsonObject root, string service, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"deployify-{service}-{Guid.NewGuid():N}.containerapp.json");
        await File.WriteAllTextAsync(path, root.ToJsonString(), new System.Text.UTF8Encoding(false), ct);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return path;
    }

    /// <summary>
    /// After every service passed its gate: deploys the apps that were given a replica for it with their
    /// own spec again, so they can scale to zero. That makes one more revision, of a template that just
    /// proved itself. Then binds the custom domains the apps don't have yet.
    /// </summary>
    public async Task CompleteAsync(AspireManifest manifest, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = Client(cfg);
        var failures = new List<string>();
        foreach (var service in _scaleBack.Keys.ToList())
        {
            if (!_scaleBack.TryRemove(service, out var pending))
            {
                continue;
            }

            var error = await ScaleBackAsync(service, pending, config, cfg, client, ct);
            if (error is not null)
            {
                failures.Add($"{service}: {error}");
            }
        }

        await BindCustomDomainsAsync(await AppsAsync(manifest, config, cfg, ct), cfg, client, ct);

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "Could not let these apps scale to zero again; they keep one replica until the next apply: " + string.Join("; ", failures));
        }
    }

    public async Task<HealthObservation> ObserveAsync(
        EnvironmentConfig config, string service, string revision, CancellationToken ct = default)
    {
        var client = Client(GetConfig(config));
        var app = await client.GetAppAsync(service, ct);
        var rev = app is null ? null : await client.GetRevisionAsync(service, revision, ct);
        return AcaRolloutHealth.Evaluate(app, rev, revision, mustRun: _mustRun.ContainsKey(revision));
    }

    /// <summary>
    /// Copies the captured revision into a new one, which Container Apps then rolls out; returns
    /// the new revision's name. An app this rollout created is deleted.
    /// </summary>
    public async Task<string?> RestoreAsync(EnvironmentConfig config, ServiceSnapshot snapshot, CancellationToken ct = default)
    {
        var client = Client(GetConfig(config));
        var service = snapshot.ServiceName;
        var app = await client.GetAppAsync(service, ct);

        if (snapshot is not { Existed: true, Revision: { } previous })
        {
            if (app is not null && !snapshot.Existed)
            {
                await client.DeleteAppAsync(service, ct);
                logger.LogInformation("Deleted new Container App {Name}.", service);
            }

            return null;
        }

        if (app is null)
        {
            throw new InvalidOperationException($"Container App '{service}' no longer exists, so it can't be rolled back.");
        }

        // Secrets first: the copied revision reads its Key Vault references when it starts.
        var cfg = GetConfig(config);
        var secretsRestored = await RestoreKeyVaultVersionsAsync(config, cfg, snapshot, ct);

        // During (or right after) a canary or blue-green the old revision still runs: send all
        // traffic back to it and stop the newer one, instead of copying it into a new revision.
        if (app.MultipleRevisions && app.LatestRevision is { } newer && newer != previous &&
            await client.GetRevisionAsync(service, previous, ct) is { Active: true })
        {
            await client.SetTrafficAsync(service, new Dictionary<string, int> { [previous] = 100 }, ct);
            await client.RemoveLabelAsync(service, CandidateLabel, ct);
            await client.DeactivateRevisionAsync(service, newer, ct);
            if (secretsRestored && await client.RestartRevisionAsync(service, previous, ct) is { } reason)
            {
                logger.LogWarning("Secrets of {Name} were restored but revision {Revision} could not be restarted: {Reason}", service, previous, reason);
            }

            logger.LogInformation("Sent all traffic of {Name} back to {Previous} and deactivated {Newer}.", service, previous, newer);
            await RecordRollbackAsync(client, service, ct);
            return previous;
        }

        if (app.LatestRevision == previous)
        {
            // The rollout never made a new revision; restart it if its secrets went back.
            if (secretsRestored && await client.RestartRevisionAsync(service, previous, ct) is { } reason)
            {
                logger.LogWarning("Secrets of {Name} were restored but revision {Revision} could not be restarted: {Reason}", service, previous, reason);
            }

            return previous;
        }

        await client.CopyRevisionAsync(service, previous, ct);
        var after = await client.GetAppAsync(service, ct);
        var restored = after?.LatestRevision
                       ?? throw new InvalidOperationException($"Azure reported no revision for '{service}' after the copy.");
        logger.LogInformation("Rolled {Name} back to {Previous} as new revision {Restored}.", service, previous, restored);
        await RecordRollbackAsync(client, service, ct);
        return restored;
    }

    /// <summary>
    /// Tags the app as no longer running the current spec, so diff and drift show it as changed (it
    /// runs an earlier version) but not as changed outside Deployify. A failure is only a warning.
    /// </summary>
    private async Task RecordRollbackAsync(AcaCliClient client, string service, CancellationToken ct)
    {
        try
        {
            await client.RecordRollbackAsync(service, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not record the rollback of {Name} ({Message}); diff will show it as changed outside Deployify.",
                service, ex.Message);
        }
    }

    public Task<bool> HasNativeRollbackAsync(EnvironmentConfig config, CancellationToken ct = default)
        => Task.FromResult(false);

    // ── Canary and blue-green: revision traffic splits ────────────────────────

    /// <summary>Label that makes a candidate reachable at <c>{app}---candidate.…</c>.</summary>
    internal const string CandidateLabel = "candidate";

    /// <summary>The revision each running candidate shares the traffic with, from its snapshot.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _stableRevision = new();

    public RolloutStrategyMode StrategyMode => RolloutStrategyMode.Driven;

    public TrafficPrecision Precision => TrafficPrecision.Exact;

    public async Task<string?> GetStrategyUnsupportedReasonAsync(
        AspireManifest manifest, EnvironmentConfig config, string service, RolloutStrategy strategy, CancellationToken ct = default)
    {
        var app = (await AppsAsync(manifest, config, GetConfig(config), ct)).FirstOrDefault(a => a.Name == service);
        return app is not null && (app.IngressType == AcaIngressType.None || !app.Ports.Any(p => p.IsHttp))
            ? "Container Apps splits traffic at the app's HTTP ingress, and this app has none (no HTTP binding, or ingressType is None)."
            : null;
    }

    /// <summary>
    /// Deploys the new spec with the traffic pinned to the running revision, so the new revision
    /// starts without traffic, and labels it so it can be tried at <c>{app}---candidate.…</c>. An app
    /// that may scale to zero gets one replica until the rollout is finished, so the candidate runs.
    /// </summary>
    public async Task<AppliedRevision> StartCandidateAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, RolloutStrategy strategy,
        ServiceSnapshot before, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var app = (await AppsAsync(manifest, config, cfg, ct)).FirstOrDefault(a => a.Name == service);
        var specPath = Path.Combine(outputDirectory, $"{service}.containerapp.json");
        if (app is null || before.Revision is not { } stable || !File.Exists(specPath))
        {
            return new AppliedRevision
            {
                ServiceName = service, Success = false,
                Error = app is null ? "not a Container App in this manifest" : $"App spec not found: {specPath}. Run 'deployify plan' first."
            };
        }

        var client = Client(cfg);
        var candidateSpec = await WriteCandidateSpecAsync(specPath, service, stable, ct, keepReplica: app.MinReplicas < 1 && app.MaxReplicas >= 1);
        DeploymentResult result;
        try
        {
            result = await ApplyOneAsync(app, config, cfg, client, outputDirectory, ct, candidateSpec, candidate: true);
        }
        finally
        {
            File.Delete(candidateSpec);
        }

        if (!result.Success)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = result.Error };
        }

        var status = await client.GetAppAsync(service, ct);
        if (status?.LatestRevision is not { } candidate)
        {
            return new AppliedRevision { ServiceName = service, Success = false, Error = "Azure reported no revision after the deploy" };
        }

        _stableRevision[service] = stable;
        _mustRun[candidate] = true;
        if (app.MinReplicas < 1 && app.MaxReplicas >= 1)
        {
            _scaleBack[service] = (app, outputDirectory);
        }

        string? url = null;
        if (candidate != stable)
        {
            try
            {
                await client.AddLabelAsync(service, CandidateLabel, candidate, ct);
                url = LabelUrl(status.Fqdn, client.App(service), CandidateLabel);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not label revision {Revision} of {Name} ({Message}); it has no preview address.",
                    candidate, service, ex.Message);
            }
        }

        return new AppliedRevision { ServiceName = service, Success = true, Revision = candidate, PreviewUrl = url };
    }

    /// <summary><c>api.happy-sea.westeurope.azurecontainerapps.io</c> → <c>https://api---candidate.happy-sea.…</c>.</summary>
    internal static string? LabelUrl(string? fqdn, string app, string label)
        => fqdn is null || !fqdn.StartsWith(app + ".", StringComparison.OrdinalIgnoreCase)
            ? null
            : $"https://{app}---{label}{fqdn[app.Length..]}";

    /// <summary>
    /// A temp copy of the app spec whose traffic all goes to <paramref name="stable"/>; with
    /// <paramref name="keepReplica"/>, with at least one replica.
    /// </summary>
    internal static async Task<string> WriteCandidateSpecAsync(
        string specPath, string service, string stable, CancellationToken ct, bool keepReplica = false)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct))!.AsObject();
        var configuration = root["properties"]?["configuration"]?.AsObject()
                            ?? throw new InvalidOperationException($"{specPath} has no properties.configuration.");
        var ingress = configuration["ingress"]?.AsObject()
                      ?? throw new InvalidOperationException($"{specPath} has no ingress to split traffic at.");
        configuration["activeRevisionsMode"] = "Multiple";
        ingress["traffic"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["revisionName"] = stable, ["weight"] = 100 });
        if (keepReplica && root["properties"]?["template"]?["scale"] is System.Text.Json.Nodes.JsonObject scale)
        {
            scale["minReplicas"] = 1;
        }

        return await WriteTempSpecAsync(root, service, ct);
    }

    public async Task<HealthObservation> ObserveCandidateAsync(
        EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var client = Client(GetConfig(config));
        var app = await client.GetAppAsync(service, ct);
        var rev = app is null ? null : await client.GetRevisionAsync(service, candidate, ct);
        return AcaRolloutHealth.EvaluateCandidate(app, rev, candidate);
    }

    public async Task<int> ShiftTrafficAsync(
        EnvironmentConfig config, string service, string candidate, int percent, CancellationToken ct = default)
    {
        if (!_stableRevision.TryGetValue(service, out var stable) || stable == candidate)
        {
            return percent; // no new revision: nothing to split
        }

        var weights = percent >= 100
            ? new Dictionary<string, int> { [candidate] = 100, [stable] = 0 }
            : new Dictionary<string, int> { [stable] = 100 - percent, [candidate] = percent };
        await Client(GetConfig(config)).SetTrafficAsync(service, weights, ct);
        return Math.Min(percent, 100);
    }

    /// <summary>
    /// Applies the generated spec, which sends all traffic to the latest revision: the candidate. An app
    /// that may scale to zero keeps its replica until <see cref="FinishAsync"/>, so this makes no new revision.
    /// </summary>
    public async Task<string?> PromoteAsync(
        AspireManifest manifest, EnvironmentConfig config, string outputDirectory, string service, string candidate,
        CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var app = (await AppsAsync(manifest, config, cfg, ct)).FirstOrDefault(a => a.Name == service)
                  ?? throw new InvalidOperationException($"'{service}' is not a Container App in this manifest.");
        var client = Client(cfg);
        var specPath = Path.Combine(outputDirectory, $"{service}.containerapp.json");
        var warm = _scaleBack.ContainsKey(service) && File.Exists(specPath) ? await WithReplicaAsync(app, specPath, service, ct) : null;
        DeploymentResult result;
        try
        {
            result = await ApplyOneAsync(app, config, cfg, client, outputDirectory, ct, warm);
        }
        finally
        {
            if (warm is not null)
            {
                File.Delete(warm);
            }
        }

        if (!result.Success)
        {
            throw new InvalidOperationException(result.Error ?? "the deploy failed");
        }

        var promoted = (await client.GetAppAsync(service, ct))?.LatestRevision ?? candidate;
        _mustRun[promoted] = true;
        return promoted;
    }

    /// <summary>
    /// Removes the preview label and deactivates the revision that ran before; an app given a replica for
    /// the rollout then goes out with its own spec again, so it can scale to zero.
    /// </summary>
    public async Task FinishAsync(EnvironmentConfig config, string service, string candidate, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = Client(cfg);
        await client.RemoveLabelAsync(service, CandidateLabel, ct);
        if (_stableRevision.TryRemove(service, out var stable) && stable != candidate)
        {
            await client.DeactivateRevisionAsync(service, stable, ct);
        }

        if (_scaleBack.TryRemove(service, out var pending) &&
            await ScaleBackAsync(service, pending, config, cfg, client, ct) is { } error)
        {
            throw new InvalidOperationException($"could not let {service} scale to zero again; it keeps one replica until the next apply: {error}");
        }
    }

    /// <summary>
    /// Deploys an app with its own spec after it ran with one replica for the health gate. That makes a
    /// revision that differs only in its scale; with several active revisions, the one with the replica is
    /// deactivated, since it would otherwise keep running without traffic. Returns the error, if any.
    /// </summary>
    private async Task<string?> ScaleBackAsync(
        string service, (AcaApp App, string OutputDirectory) pending, EnvironmentConfig config, AcaTargetConfig cfg,
        AcaCliClient client, CancellationToken ct)
    {
        var before = (await client.GetAppAsync(service, ct))?.LatestRevision;
        var result = await ApplyOneAsync(pending.App, config, cfg, client, pending.OutputDirectory, ct);
        if (!result.Success)
        {
            return result.Error ?? "the deploy failed";
        }

        var after = (await client.GetAppAsync(service, ct))?.LatestRevision;
        if (pending.App.Rollout.IsProgressive && before is not null && after is not null && before != after)
        {
            try
            {
                await client.DeactivateRevisionAsync(service, before, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not deactivate revision {Revision} of {Name} ({Message}); it keeps a replica.",
                    before, service, ex.Message);
            }
        }

        return null;
    }

    // ── Explain ───────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var apps = await AppsAsync(manifest, config, cfg, ct);

        return [
            .. apps.Select(app => new ServiceExplanation
            {
                Name = app.Name,
                Image = app.Image,
                ImageTag = app.ImageTag,
                Count = app.MaxReplicas,
                Env = ResolvedEnvironment.ForDisplay(app.Env.Concat(app.KeyVaultEnv.Select(k => KeyValuePair.Create(k.Key, $"(Key Vault) {k.Value}"))).ToDictionary(), app.SecretEnv),
                Ports = [.. app.Ports.Select(p => $"{p.ContainerPort}/{p.Protocol}")],
                Dependencies = app.Dependencies,
                AdditionalInfo = new Dictionary<string, string>
                {
                    ["resourceGroup"] = cfg.ResourceGroup,
                    ["location"] = cfg.Location,
                    ["environment"] = cfg.EnvironmentName,
                    ["app"] = AcaNames.App(cfg.AppPrefix, app.Name),
                    ["command"] = app.Command is null && app.Args is null
                        ? "the image's own"
                        : string.Join(' ', (app.Command ?? []).Concat(app.Args ?? [])),
                    ["probes"] = app.Settings?.Container.ContainsKey("probes") == true ? "changed by the service's settings"
                        : app.Probes.Count > 0 ? string.Join(", ", app.Probes)
                        : AcaManifestGenerator.HasIngress(app) ? "TCP (Container Apps' own)" : "no",
                    ["volumes"] = app.Volumes.Count == 0
                        ? "no"
                        : cfg.Volumes switch
                        {
                            AcaVolumeMode.AzureFiles => string.Join(", ", app.Volumes.Select(v => $"{v.Target} (Azure Files share {AcaVolumes.ShareName(cfg, v)})")),
                            AcaVolumeMode.Ephemeral => string.Join(", ", app.Volumes.Select(v => $"{v.Target} (EmptyDir, lost with the replica)")),
                            _ => "refused (set aca.volumes)"
                        },
                    ["ingress"] = app.IngressType.ToString().ToLowerInvariant(),
                    ["identity"] = app.AzureIdentityId is { } id ? id[(id.LastIndexOf('/') + 1)..] : "none for the AppHost's Azure resources",
                    ["customDomains"] = app.CustomDomains.Count == 0 ? "no" : string.Join(", ", app.CustomDomains.Select(d => d.Name)),
                    ["minReplicas"] = app.MinReplicas.ToString(),
                    ["maxReplicas"] = app.MaxReplicas.ToString(),
                    ["cpu"] = $"{app.Cpu} cores",
                    ["memory"] = app.Memory,
                    ["type"] = app.IsProjectService ? "project" : "container"
                }
            })
        ];
    }

    // ── Graph ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ServiceDependency>> GetDependenciesAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return 
        [
            .. (await AppsAsync(manifest, config, cfg, ct))
                .SelectMany(app => app.Dependencies.Select(dep =>
                    new ServiceDependency { From = dep, To = app.Name }))
        ];
    }

    // ── Diff ──────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string outputDirectory,
        CancellationToken ct = default)
    {
        var cfg = await ConfigWithSubscriptionAsync(config, ct);
        return [.. await AzureDiffAsync(manifest, config, cfg, ct), .. await DiffAsync(await AppsAsync(manifest, config, cfg, ct), config, cfg, Client(cfg), ct)];
    }

    /// <summary>
    /// For each app, from one <c>az containerapp list</c>: new when it has no app; changed when the spec
    /// it would deploy differs from the one its last deploy recorded (<see cref="AcaFingerprint.SpecTag"/>),
    /// or when what Azure runs differs from what it ran right after that deploy
    /// (<see cref="AcaFingerprint.LiveTag"/>: a change made outside Deployify). Only apps tagged as
    /// Deployify's, and not for another environment, can show as removed. When Azure can't be asked,
    /// every app is unknown: never new, and nothing is removed.
    /// </summary>
    private async Task<IReadOnlyList<DiffEntry>> DiffAsync(
        IReadOnlyList<AcaApp> apps, EnvironmentConfig config, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        IReadOnlyList<AcaListedApp> listed;
        try
        {
            listed = await client.ListAppsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Could not list the Container Apps: {Message}", ex.Message);
            return [.. apps.Select(a => new DiffEntry { ServiceName = a.Name, Kind = DiffKind.Unknown, Reason = ex.Message })];
        }

        var byService = listed.GroupBy(a => a.Service, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var entries = new List<DiffEntry>();
        foreach (var app in apps)
        {
            if (!byService.TryGetValue(app.Name, out var live))
            {
                entries.Add(new DiffEntry { ServiceName = app.Name, Kind = DiffKind.Added });
                continue;
            }

            var spec = AcaFingerprint.Spec(_generator.SpecJson(app, config, cfg));
            entries.Add(live switch
            {
                { DeployedSpec: null } or { DeployedLive: null } => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "spec",
                    Reason = "no record of what Deployify deployed (deployed by an earlier version, or by hand)"
                },
                { DeployedSpec: AcaFingerprint.RolledBack } => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "spec", OldValue = live.DeployedSpec, NewValue = spec,
                    Reason = "rolled back to an earlier revision"
                },
                _ when live.DeployedSpec != spec => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "spec", OldValue = live.DeployedSpec, NewValue = spec
                },
                _ when live.HasIngress && !AcaManifestGenerator.HasIngress(app) => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "ingress", OldValue = "on", NewValue = "off",
                    Reason = "it still has ingress, although it has no endpoint anymore"
                },
                _ when live.DeployedLive != live.Live => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "live", OldValue = live.DeployedLive, NewValue = live.Live,
                    Reason = "changed outside Deployify since its last deploy"
                },
                _ when app.CustomDomains.Where(d => !live.CustomDomains.Any(l => l.Satisfies(d))).Select(d => d.Name).ToList() is { Count: > 0 } domains => new DiffEntry
                {
                    ServiceName = app.Name, Kind = DiffKind.Changed, Field = "customDomains", NewValue = string.Join(", ", domains),
                    Reason = "not bound yet; apply binds it once its DNS records are there"
                },
                _ => new DiffEntry { ServiceName = app.Name, Kind = DiffKind.Unchanged }
            });
        }

        var desired = apps.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in listed.Where(a => !desired.Contains(a.Service) &&
                                               AcaOwnership.IsOurs(a.Managed, a.Environment, cfg.DeployifyEnvironment)))
        {
            entries.Add(new DiffEntry { ServiceName = gone.Service, Kind = DiffKind.Removed });
        }

        return entries;
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    /// <summary>
    /// The tagged apps, and the tagged jobs that run-once projects left between their runs: a job's name is a
    /// service's name, so prune keeps the jobs the manifest still runs and removes the others, and destroy removes all.
    /// </summary>
    public async Task<IReadOnlyList<ManagedService>> ListManagedAsync(EnvironmentConfig config, CancellationToken ct = default)
    {
        var client = Client(GetConfig(config));
        var apps = (await client.GetManagedAppsAsync(ct)).Select(m => new ManagedService(m.Name, m.Id, m.Environment));
        var jobs = (await client.ListJobsAsync(ct)).Where(j => j.Managed)
            .Select(j => new ManagedService(j.Job.Name, j.Job.Id, j.Job.Environment));
        return [.. apps.Concat(jobs).DistinctBy(s => s.Name, StringComparer.Ordinal)];
    }

    /// <summary>Deletes the service's app, and this environment's job of the same name if there is one.</summary>
    public async Task DeleteServiceAsync(EnvironmentConfig config, string service, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var client = Client(cfg);
        await client.DeleteAppAsync(service, ct);
        logger.LogInformation("Deleted Container App {Name}.", service);

        var job = await client.GetJobOwnershipAsync(service, ct);
        if (job.Exists && AcaOwnership.IsOurs(job.Managed, job.Environment, cfg.DeployifyEnvironment))
        {
            await client.DeleteJobAsync(service, ct);
            logger.LogInformation("Deleted Container Apps job {Name}.", service);
        }
    }

    /// <summary>The resource group's jobs, listed once per process (see <see cref="RemoveFormerJobAsync"/>).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<IReadOnlyList<(AcaManagedApp Job, bool Managed)>>> _jobs = new();

    /// <summary>
    /// When a run-once project became a service: removes the job its runs left, which is this environment's
    /// and has the service's name, so it isn't left behind with its own identity, secrets and history.
    /// </summary>
    private async Task RemoveFormerJobAsync(AcaApp app, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        var key = $"{cfg.SubscriptionId}/{cfg.ResourceGroup}/{cfg.AppPrefix}";
        var list = _jobs.GetOrAdd(key, _ => client.ListJobsAsync(ct));
        IReadOnlyList<(AcaManagedApp Job, bool Managed)> jobs;
        try
        {
            jobs = await list;
        }
        catch
        {
            _jobs.TryRemove(new(key, list));
            throw;
        }

        var former = jobs.FirstOrDefault(j => j.Job.Name == app.Name);
        if (former.Job is null || !AcaOwnership.IsOurs(former.Managed, former.Job.Environment, cfg.DeployifyEnvironment))
        {
            return;
        }

        await client.DeleteJobAsync(app.Name, ct);
        _jobs[key] = Task.FromResult<IReadOnlyList<(AcaManagedApp Job, bool Managed)>>([.. jobs.Where(j => j.Job.Name != app.Name)]);
        logger.LogInformation("Deleted the Container Apps job {Name} from when it ran once on each apply.", app.Name);
    }

    public Task<IReadOnlyList<string>> DescribeKeptAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return Task.FromResult<IReadOnlyList<string>>(
        [
            $"the resource group '{cfg.ResourceGroup}', the Container Apps environment '{cfg.EnvironmentName}' and its Log Analytics workspace" +
            (options.RemoveVolumes && !IsAppsGroup(cfg) ? ", unless the environment is in a network of the AppHost's" : ""),
            "Key Vault secrets (Deployify only references them)",
            "Azure Files shares of volumes, with their data and their storage account",
            AzureKept(cfg, options),
            "Dapr components of the Container Apps environment",
            "the container registry, with its images"
        ]);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static AcaTargetConfig GetConfig(EnvironmentConfig config)
    {
        var cfg = config.TargetConfig.TryGetValue("aca", out var raw) && raw is JsonElement el
            ? el.Deserialize<AcaTargetConfig>(TargetConfigJsonOptions.Default) ?? new AcaTargetConfig()
            : new AcaTargetConfig();
        cfg.DeployifyEnvironment = config.Name;
        return cfg;
    }
}
