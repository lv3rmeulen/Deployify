using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Thin wrapper around the Azure CLI for Container Apps operations.
/// Requires `az` to be installed and logged in (`az login` or service principal env vars).
/// </summary>
public sealed class AcaCliClient(AcaTargetConfig config, ILogger logger, IProcessRunner? runner = null)
{
    private readonly IProcessRunner _runner = runner ?? ProcessRunner.Default;

    /// <summary>
    /// The Container App (or job) that runs <paramref name="service"/>. Every method here takes service
    /// names and returns them; only the az command lines carry app names.
    /// </summary>
    public string App(string service) => AcaNames.App(config.AppPrefix, service);

    // ── Availability ──────────────────────────────────────────────────────────

    public static Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => IsAvailableAsync(ProcessRunner.Default, ct);

    public static Task<bool> IsAvailableAsync(IProcessRunner runner, CancellationToken ct = default)
        => runner.IsAvailableAsync("az", ["--version"], ct: ct);

    // ── Ping ──────────────────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> PingAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "env", "show", "--name", config.EnvironmentName,
            "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit == 0)
        {
            return (true, null);
        }

        // A missing environment (or resource group) is fine: apply creates it. Anything else,
        // such as a failed sign-in or an unknown subscription, is not.
        if (IsNotFound(output))
        {
            return (true, null);
        }

        return (false, $"Cannot reach Azure Container Apps: {output.Trim()}");
    }

    // ── Environment ───────────────────────────────────────────────────────────

    /// <summary>Whether the Container Apps environment exists (see <see cref="GetEnvironmentAsync"/>).</summary>
    public async Task<bool> EnvironmentExistsAsync(CancellationToken ct = default) => await GetEnvironmentAsync(ct) is not null;

    /// <summary>
    /// The Container Apps environment, or null when it (or its resource group) doesn't exist.
    /// Throws when Azure can't be asked, so an outage is never taken for "missing".
    /// </summary>
    internal async Task<AcaEnvironment?> GetEnvironmentAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "env", "show", "--name", config.EnvironmentName,
            "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? null
                : throw new InvalidOperationException(
                    $"Failed to read Container Apps environment '{config.EnvironmentName}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "{}" : output);
        var root = doc.RootElement;
        var properties = Child(root, "properties");
        var network = Child(properties, "vnetConfiguration");
        return new AcaEnvironment(
            config.EnvironmentName, AcaJson.Str(root, "id") ?? "", AcaJson.Str(root, "location") ?? "",
            AcaJson.Str(properties, "defaultDomain") ?? "", AcaJson.Str(properties, "staticIp") ?? "",
            AcaJson.Str(network, "infrastructureSubnetId") is { Length: > 0 } subnet ? subnet : null,
            Child(network, "internal").ValueKind == JsonValueKind.True,
            AcaJson.Str(Child(root, "tags"), AcaOwnership.ManagedByTag) == AcaOwnership.ManagedByValue);

        static JsonElement Child(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var child) ? child : default;
    }

    /// <summary>The apps and jobs of the resource group that run in the environment, whoever they belong to.</summary>
    internal async Task<IReadOnlyList<string>> ListInEnvironmentAsync(AcaEnvironment environment, CancellationToken ct = default)
    {
        var names = new List<string>();
        foreach (string[] kind in new string[][] { ["containerapp"], ["containerapp", "job"] })
        {
            var output = await RunOrThrowAsync($"list what runs in Container Apps environment '{environment.Name}'", ct,
                [.. kind, "list", "--resource-group", config.ResourceGroup, "--output", "json"]);
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "[]" : output);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("properties", out var properties) &&
                    (AcaJson.Str(properties, "environmentId") ?? AcaJson.Str(properties, "managedEnvironmentId")) is { } id &&
                    id.EndsWith($"/managedEnvironments/{environment.Name}", StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(AcaJson.Str(item, "name") ?? "?");
                }
            }
        }

        return names;
    }

    /// <summary>Deletes the Container Apps environment, and waits until Azure is done.</summary>
    internal Task DeleteEnvironmentAsync(CancellationToken ct = default)
        => RunOrThrowAsync($"delete Container Apps environment '{config.EnvironmentName}'", ct,
            ["containerapp", "env", "delete", "--name", config.EnvironmentName, "--resource-group", config.ResourceGroup, "--yes"]);

    /// <summary>
    /// Creates what the apps need and is missing: the resource group, the Log Analytics workspace
    /// and the Container Apps environment, all in <see cref="AcaTargetConfig.Location"/> and tagged
    /// as Deployify's, the environment in its virtual network when it should be in one. Does nothing when the environment
    /// exists, and throws when that one isn't in the network. Returns true when it created it.
    /// </summary>
    public async Task<bool> EnsureEnvironmentAsync(CancellationToken ct = default)
    {
        if (AcaNetwork.SettingsProblem(config) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        if (await GetEnvironmentAsync(ct) is { } existing)
        {
            return AcaNetwork.Mismatch(config, existing) is { } mismatch ? throw new InvalidOperationException(mismatch) : false;
        }

        var network = AcaNetwork.Wanted(config);
        if (network is { SubnetId: null })
        {
            // Never without it: an environment can't be moved into a network later.
            throw new InvalidOperationException($"The virtual network for Container Apps environment '{config.EnvironmentName}' isn't created yet; 'deployify apply' creates it.");
        }


        var tags = new[] { "--tags", $"{AcaOwnership.ManagedByTag}={AcaOwnership.ManagedByValue}" };

        var (groupExit, groupOutput) = await RunAsync(BuildArgs(
            "group", "exists", "--name", config.ResourceGroup, "--output", "tsv"), ct);
        if (groupExit != 0)
        {
            throw new InvalidOperationException($"Failed to look up resource group '{config.ResourceGroup}': {groupOutput.Trim()}");
        }

        if (!string.Equals(groupOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("Creating resource group {Group} in {Location}.", config.ResourceGroup, config.Location);
            await RunOrThrowAsync($"create resource group '{config.ResourceGroup}'", ct,
            [
                "group", "create", "--name", config.ResourceGroup, "--location", config.Location, .. tags, "--output", "none"
            ]);
        }

        var workspaceId = await GetWorkspaceIdAsync(ct);
        if (workspaceId is null)
        {
            logger.LogInformation("Creating Log Analytics workspace {Workspace}.", config.LogAnalyticsWorkspaceName);
            workspaceId = (await RunOrThrowAsync($"create Log Analytics workspace '{config.LogAnalyticsWorkspaceName}'", ct,
            [
                "monitor", "log-analytics", "workspace", "create", "--resource-group", config.ResourceGroup,
                "--workspace-name", config.LogAnalyticsWorkspaceName, "--location", config.Location, .. tags,
                "--query", "customerId", "--output", "tsv"
            ])).Trim();
        }

        // The shared key is a credential: neither its output nor the command that carries it is logged.
        var key = (await RunOrThrowAsync($"read the key of Log Analytics workspace '{config.LogAnalyticsWorkspaceName}'", ct,
        [
            "monitor", "log-analytics", "workspace", "get-shared-keys", "--resource-group", config.ResourceGroup,
            "--workspace-name", config.LogAnalyticsWorkspaceName, "--query", "primarySharedKey", "--output", "tsv"
        ], sensitive: true)).Trim();

        logger.LogInformation("Creating Container Apps environment {Environment} in {Location}; this takes a few minutes.",
            config.EnvironmentName, config.Location);
        await RunOrThrowAsync($"create Container Apps environment '{config.EnvironmentName}'", ct,
        [
            "containerapp", "env", "create", "--name", config.EnvironmentName, "--resource-group", config.ResourceGroup,
            "--location", config.Location, "--logs-destination", "log-analytics",
            "--logs-workspace-id", workspaceId, "--logs-workspace-key", key,
            .. network is null ? Array.Empty<string>() : ["--infrastructure-subnet-resource-id", network.SubnetId!, "--internal-only", network.Internal ? "true" : "false"],
            .. tags, "--output", "none"
        ], sensitive: true);
        return true;
    }

    /// <summary>
    /// Makes an Azure Files share ready for a volume: creates it in the storage account when it doesn't
    /// exist, and registers it on the Container Apps environment as <paramref name="storageName"/>
    /// (which updates the registration of an existing one).
    /// </summary>
    public async Task EnsureVolumeAsync(string share, string storageName, bool readOnly, CancellationToken ct = default)
    {
        var account = AcaVolumes.Account(config);
        var accountGroup = AcaVolumes.AccountGroup(config);

        var exists = (await RunOrThrowAsync($"look up Azure Files share '{share}' in storage account '{account}'", ct,
        [
            "storage", "share-rm", "exists", "--storage-account", account, "--resource-group", accountGroup,
            "--name", share, "--query", "exists", "--output", "tsv"
        ])).Trim();
        if (!string.Equals(exists, "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("Creating Azure Files share {Share} in storage account {Account}.", share, account);
            await RunOrThrowAsync($"create Azure Files share '{share}' in storage account '{account}'", ct,
            [
                "storage", "share-rm", "create", "--storage-account", account, "--resource-group", accountGroup,
                "--name", share, "--output", "none"
            ]);
        }

        // The account key is a credential: neither its output nor the command that carries it is logged.
        var key = (await RunOrThrowAsync($"read the key of storage account '{account}'", ct,
        [
            "storage", "account", "keys", "list", "--account-name", account, "--resource-group", accountGroup,
            "--query", "[0].value", "--output", "tsv"
        ], sensitive: true)).Trim();

        await RunOrThrowAsync($"register Azure Files share '{share}' on Container Apps environment '{config.EnvironmentName}'", ct,
        [
            "containerapp", "env", "storage", "set", "--name", config.EnvironmentName, "--resource-group", config.ResourceGroup,
            "--storage-name", storageName, "--azure-file-account-name", account, "--azure-file-account-key", key,
            "--azure-file-share-name", share, "--access-mode", readOnly ? "ReadOnly" : "ReadWrite", "--output", "none"
        ], sensitive: true);
    }

    // ── Dapr components ───────────────────────────────────────────────────────

    /// <summary>The Dapr components of the Container Apps environment. Throws when Azure can't be asked.</summary>
    public async Task<IReadOnlyList<AcaDaprComponent>> ListDaprComponentsAsync(CancellationToken ct = default)
        => AcaDaprComponents.ParseList(await RunOrThrowAsync($"list the Dapr components of Container Apps environment '{config.EnvironmentName}'", ct,
        [
            "containerapp", "env", "dapr-component", "list", "--name", config.EnvironmentName,
            "--resource-group", config.ResourceGroup, "--output", "json"
        ]));

    /// <summary>Creates or replaces a Dapr component in the Container Apps environment.</summary>
    public async Task SetDaprComponentAsync(AcaDaprComponent component, CancellationToken ct = default)
    {
        var path = Path.Combine(Path.GetTempPath(), $"deployify-{Guid.NewGuid():N}.daprcomponent.json");
        try
        {
            await File.WriteAllTextAsync(path, component.ToJson(), new System.Text.UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            await RunOrThrowAsync($"deploy Dapr component '{component.Name}' to Container Apps environment '{config.EnvironmentName}'", ct,
            [
                "containerapp", "env", "dapr-component", "set", "--name", config.EnvironmentName, "--resource-group", config.ResourceGroup,
                "--dapr-component-name", component.Name, "--yaml", path, "--output", "none"
            ]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The Log Analytics workspace's ID (its customer ID), or null when it doesn't exist.</summary>
    private async Task<string?> GetWorkspaceIdAsync(CancellationToken ct)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "monitor", "log-analytics", "workspace", "show", "--resource-group", config.ResourceGroup,
            "--workspace-name", config.LogAnalyticsWorkspaceName, "--query", "customerId", "--output", "tsv"), ct);
        if (exit == 0)
        {
            return output.Trim() is { Length: > 0 } id ? id : null;
        }

        return IsNotFound(output)
            ? null
            : throw new InvalidOperationException(
                $"Failed to read Log Analytics workspace '{config.LogAnalyticsWorkspaceName}': {output.Trim()}");
    }

    private async Task<string> RunOrThrowAsync(string what, CancellationToken ct, string[] command, bool sensitive = false)
    {
        var args = BuildArgs(command);
        var result = sensitive
            ? await _runner.RunAsync(new ProcessSpec("az", args) { Sensitive = true }, ct)
            : await _runner.RunAsync(new ProcessSpec("az", args) { Log = logger }, ct);
        if (result.ExitCode != 0)
        {
            // An az error names the problem, never the key, but keep the first line only to be sure.
            var error = sensitive ? result.Output.Trim().Split('\n', 2)[0].Trim() : result.Output.Trim();
            throw new InvalidOperationException($"Failed to {what}: {error}");
        }

        return result.Output;
    }

    // ── Running apps ──────────────────────────────────────────────────────────

    /// <summary>
    /// The services that have an app in the resource group. Throws when Azure can't be asked, so an
    /// outage is never taken for "no apps" (which would create apps that exist, or plan them as new).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetRunningAppNamesAsync(CancellationToken ct = default)
        => [.. (await ListAppsAsync(ct)).Select(a => a.Service)];

    /// <summary>This environment's apps in the resource group, with what diff compares. Throws when Azure can't be asked.</summary>
    public async Task<IReadOnlyList<AcaListedApp>> ListAppsAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "list", "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            // A resource group that doesn't exist yet holds no apps.
            return output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase)
                ? []
                : throw new InvalidOperationException($"Failed to list Container Apps in {config.ResourceGroup}: {output.Trim()}");
        }

        try
        {
            return AcaOwnership.ParseList(output, config.AppPrefix);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Could not read the Container Apps in {config.ResourceGroup}: {ex.Message}", ex);
        }
    }

    // ── Create / update app ───────────────────────────────────────────────────

    /// <summary>
    /// What an update must also do because <c>az containerapp update --yaml</c> only changes what the spec has, and
    /// drops its nulls: a setting the spec no longer has would stay. <c>DropIngress</c>: ingress has to be disabled
    /// by a command of its own. <c>Path</c>: a temp copy of the spec that turns the other leftovers off, or null
    /// when there are none.
    /// </summary>
    private async Task<(string? Path, bool DropIngress)> LeftoversAsync(
        AcaListedApp existing, string appName, string specPath, bool keepDapr, CancellationToken ct)
    {
        var spec = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct))!;
        if (spec["properties"]?["configuration"] is not System.Text.Json.Nodes.JsonObject configuration)
        {
            return (null, false);
        }

        var ingress = configuration["ingress"] as System.Text.Json.Nodes.JsonObject;
        var changed = false;
        if (existing.DaprEnabled && !keepDapr && !configuration.ContainsKey("dapr"))
        {
            configuration["dapr"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = false };
            changed = true;
        }

        if (existing.HasAdditionalPorts && ingress is not null && !ingress.ContainsKey("additionalPortMappings"))
        {
            ingress["additionalPortMappings"] = new System.Text.Json.Nodes.JsonArray();
            changed = true;
        }

        // Left from a canary, it would keep the old revision running next to the new one.
        if (existing.MultipleRevisions && !configuration.ContainsKey("activeRevisionsMode"))
        {
            configuration["activeRevisionsMode"] = "Single";
            changed = true;
        }

        // A spec with secrets replaces the app's, and one without leaves them all.
        var secrets = configuration["secrets"] as System.Text.Json.Nodes.JsonArray;
        var wanted = (secrets ?? []).Select(s => s?["name"]?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (existing.SecretNames.Any(name => !wanted.Contains(name)))
        {
            var keep = (await GetSecretsToKeepAsync(appName, AcaDeploymentTarget.RevisionsKeepingSecrets, ct))
                .Where(s => !wanted.Contains(s["name"]!.GetValue<string>())).ToList();
            if (secrets is null ? keep.Count < existing.SecretNames.Count : keep.Count > 0)
            {
                secrets ??= [];
                foreach (var secret in keep)
                {
                    secrets.Add(secret);
                }

                configuration["secrets"] = secrets.Parent is null ? secrets : secrets.DeepClone();
                changed = true;
            }
        }

        var dropIngress = existing.HasIngress && ingress is null;
        if (!changed)
        {
            return (null, dropIngress);
        }

        var path = Path.Combine(Path.GetTempPath(), $"deployify-{Guid.NewGuid():N}.containerapp.json");
        await File.WriteAllTextAsync(path, "", ct);
        if (!OperatingSystem.IsWindows())
        {
            // Before the content: the spec can hold inline secrets.
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await File.WriteAllTextAsync(path, spec.ToJsonString(), new System.Text.UTF8Encoding(false), ct);
        return (path, dropIngress);
    }

    public Task<string> DeployAppAsync(string appSpecPath, string appName, CancellationToken ct = default)
        => DeployAppAsync(appSpecPath, appName, specHash: null, ct);

    /// <summary>
    /// Creates or updates the app from its spec and tags it: as Deployify's, and with
    /// <paramref name="specHash"/> and the fingerprint of what Azure now runs (see <see cref="AcaFingerprint"/>).
    /// Turns off what an existing app has and the spec doesn't (see <see cref="LeftoversAsync"/>); Dapr not with <paramref name="keepDapr"/>: a canary or
    /// blue-green candidate shares the setting with the running revision, which may still need its sidecar.
    /// </summary>
    public async Task<string> DeployAppAsync(string appSpecPath, string appName, string? specHash, CancellationToken ct = default, bool keepDapr = false)
    {
        var existing = (await ListAppsAsync(ct)).FirstOrDefault(a => a.Service == appName);
        var (adjusted, dropIngress) = existing is null ? (null, false) : await LeftoversAsync(existing, appName, appSpecPath, keepDapr, ct);

        var args = existing is not null
            // Update via ARM template / YAML
            ? BuildArgs("containerapp", "update", "--name", App(appName), "--resource-group", config.ResourceGroup,
                "--yaml", adjusted ?? appSpecPath, "--output", "json")
            : BuildArgs("containerapp", "create", "--name", App(appName), "--resource-group", config.ResourceGroup,
                "--environment", config.EnvironmentName, "--yaml", appSpecPath, "--output", "json");

        int exit;
        string output;
        try
        {
            if (dropIngress)
            {
                // Before the update: with ingress on, Container Apps probes its port, and a new revision that no
                // longer listens there would never be ready. A failure stops the deploy, so an app that should
                // not be reachable is never reported as deployed.
                await RunOrThrowAsync($"turn off ingress on Container App '{App(appName)}'", ct,
                [
                    "containerapp", "ingress", "disable", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "none"
                ]);
                logger.LogInformation("Turned off ingress on Container App {Name}, which has no endpoint anymore.", appName);
            }

            (exit, output) = await RunAsync(args, ct);
        }
        finally
        {
            if (adjusted is not null)
            {
                File.Delete(adjusted);
            }
        }

        if (exit != 0)
        {
            throw new InvalidOperationException(
                $"Failed to deploy Container App '{appName}': {output.Trim()}");
        }

        string id;
        try
        {
            using var doc = JsonDocument.Parse(output);
            id = doc.RootElement.GetProperty("id").GetString()!;
        }
        catch
        {
            return $"{config.ResourceGroup}/{appName}";
        }

        // Read the app back the way diff will (a GET, like list), not from the deploy's own output.
        var (showExit, shown) = await RunAsync(BuildArgs(
            "containerapp", "show", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        string? live = null;
        if (showExit == 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(shown);
                live = AcaFingerprint.Live(doc.RootElement);
            }
            catch (JsonException)
            {
                // Without it, diff shows the app as changed until the next deploy records it.
            }
        }

        await TagAppAsync(appName, id, ct, specHash, live);
        return id;
    }

    /// <summary>
    /// After a rollback: records what the app runs now, and that it no longer runs the current spec
    /// (<see cref="AcaFingerprint.RolledBack"/>), so diff shows it as changed but not as changed outside Deployify.
    /// </summary>
    public async Task RecordRollbackAsync(string appName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "show", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            logger.LogWarning("Could not read Container App {Name} after the rollback ({Output}); diff will show it as changed outside Deployify.",
                appName, output.Trim());
            return;
        }

        using var doc = JsonDocument.Parse(output);
        await TagAppAsync(appName, doc.RootElement.GetProperty("id").GetString()!, ct,
            AcaFingerprint.RolledBack, AcaFingerprint.Live(doc.RootElement));
    }

    /// <summary>
    /// Puts the ownership tags on the app (an ARM tag change, no new revision), so apps created
    /// before Deployify tagged them are adopted on their next deploy. A failure is only a warning.
    /// </summary>
    private async Task TagAppAsync(string appName, string resourceId, CancellationToken ct,
        string? specHash = null, string? live = null)
    {
        List<string> tags =
        [
            $"{AcaOwnership.ManagedByTag}={AcaOwnership.ManagedByValue}",
            $"{AcaOwnership.ServiceTag}={appName}"
        ];
        if (config.DeployifyEnvironment is { Length: > 0 } env)
        {
            tags.Add($"{AcaOwnership.EnvironmentTag}={env}");
        }

        if (specHash is not null)
        {
            tags.Add($"{AcaFingerprint.SpecTag}={specHash}");
        }

        if (live is not null)
        {
            tags.Add($"{AcaFingerprint.LiveTag}={live}");
        }

        var (exit, output) = await RunAsync(BuildArgs(
            ["resource", "tag", "--ids", resourceId, "--is-incremental", "--tags", .. tags, "--output", "none"]), ct);
        if (exit != 0)
        {
            logger.LogWarning("Could not tag Container App {Name} ({Output}); destroy and prune will leave it alone, and diff will show it as changed.",
                appName, output.Trim());
        }
    }

    /// <summary>Apps in the resource group that carry Deployify's ownership tag. Throws when Azure can't be asked.</summary>
    public async Task<IReadOnlyList<AcaManagedApp>> GetManagedAppsAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "list", "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list Container Apps in {config.ResourceGroup}: {output.Trim()}");
        }

        try
        {
            return AcaOwnership.ParseManaged(output, config.AppPrefix);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Could not read the Container Apps in {config.ResourceGroup}: {ex.Message}", ex);
        }
    }

    // ── Validate ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The required fields the spec lacks. <paramref name="requireEnvironmentId"/> false: the environment ID isn't
    /// checked, for a spec written without a known subscription.
    /// </summary>
    public async Task<IReadOnlyList<string>> ValidateAppSpecAsync(
        string specPath, CancellationToken ct = default, bool requireEnvironmentId = true)
    {
        var errors = new List<string>();
        try
        {
            var json = await File.ReadAllTextAsync(specPath, ct);
            var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("name", out _))
            {
                errors.Add("Missing required field: name");
            }

            if (!root.TryGetProperty("location", out _))
            {
                errors.Add("Missing required field: location");
            }

            if (!root.TryGetProperty("properties", out var props))
            {
                errors.Add("Missing required field: properties");
            }
            else
            {
                if (requireEnvironmentId && !props.TryGetProperty("environmentId", out _))
                {
                    errors.Add("Missing required field: properties.environmentId");
                }

                if (!props.TryGetProperty("template", out var tmpl))
                {
                    errors.Add("Missing required field: properties.template");
                }
                else if (!tmpl.TryGetProperty("containers", out _))
                {
                    errors.Add("Missing required field: properties.template.containers");
                }
            }
        }
        catch (JsonException ex)
        {
            errors.Add($"Invalid JSON: {ex.Message}");
        }

        return errors;
    }

    // ── App revision info ─────────────────────────────────────────────────────

    public async Task<string?> GetLatestRevisionAsync(
        string appName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "list", "--name", App(appName),
            "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            return null;
        }

        try
        {
            var revisions = JsonDocument.Parse(output).RootElement;
            return revisions.EnumerateArray()
                .OrderByDescending(r => r.GetProperty("properties")
                    .GetProperty("createdTime").GetString())
                .Select(r => r.GetProperty("name").GetString())
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The app's secrets that a deploy has to keep, as entries for its spec. Dropped are only the ones whose last
    /// users are inactive revisions older than the <paramref name="recent"/> newest: active revisions read theirs,
    /// and a rollback copies a recent one. A secret that no revision's env refers to isn't Deployify's (a registry
    /// password or a sign-in secret set up by hand) and is kept. An inline secret's entry only has its name: Azure
    /// doesn't return the value, and <c>az containerapp update</c> fills in the one the app has.
    /// </summary>
    public async Task<IReadOnlyList<System.Text.Json.Nodes.JsonObject>> GetSecretsToKeepAsync(
        string appName, int recent, CancellationToken ct = default)
    {
        var shown = await RunOrThrowAsync($"read Container App '{appName}'", ct,
        [
            "containerapp", "show", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "json"
        ]);
        if (System.Text.Json.Nodes.JsonNode.Parse(shown)?["properties"]?["configuration"]?["secrets"]
            is not System.Text.Json.Nodes.JsonArray { Count: > 0 } secrets)
        {
            return [];
        }

        var output = await RunOrThrowAsync($"list the revisions of '{appName}'", ct,
        [
            "containerapp", "revision", "list", "--name", App(appName), "--resource-group", config.ResourceGroup, "--all", "--output", "json"
        ]);
        var revisions = System.Text.Json.Nodes.JsonNode.Parse(output) as System.Text.Json.Nodes.JsonArray ?? [];
        var inUse = new HashSet<string>(StringComparer.Ordinal);
        var wasInUse = new HashSet<string>(StringComparer.Ordinal);
        var ordered = revisions.OfType<System.Text.Json.Nodes.JsonObject>()
            .OrderByDescending(r => r["properties"]?["createdTime"]?.GetValue<string>() ?? "", StringComparer.Ordinal)
            .Select((r, i) => (Properties: r["properties"], Index: i));
        foreach (var (properties, index) in ordered)
        {
            var names = index < recent || properties?["active"]?.GetValue<bool>() == true ? inUse : wasInUse;
            if (properties?["template"]?["containers"] is System.Text.Json.Nodes.JsonArray containers)
            {
                names.UnionWith(containers.SelectMany(c => c?["env"] as System.Text.Json.Nodes.JsonArray ?? [])
                    .Select(env => env?["secretRef"]?.GetValue<string>()).OfType<string>());
            }
        }

        var keep = new List<System.Text.Json.Nodes.JsonObject>();
        foreach (var secret in secrets.OfType<System.Text.Json.Nodes.JsonObject>())
        {
            if (secret["name"]?.GetValue<string>() is not { } name || (wasInUse.Contains(name) && !inUse.Contains(name)))
            {
                continue;
            }

            var entry = new System.Text.Json.Nodes.JsonObject { ["name"] = name };
            if (secret["keyVaultUrl"] is { } url)
            {
                entry["keyVaultUrl"] = url.DeepClone();
                entry["identity"] = secret["identity"]?.DeepClone();
            }

            keep.Add(entry);
        }

        return keep;
    }

    /// <summary>
    /// Restarts a revision, so it reads Key Vault secrets again. Returns null, or why it couldn't.
    /// </summary>
    public async Task<string?> RestartRevisionAsync(string appName, string revision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "restart", "--name", App(appName),
            "--resource-group", config.ResourceGroup, "--revision", revision), ct);
        if (exit == 0)
        {
            return null;
        }

        var error = output.Trim();
        return error.Length > 0
            ? error
            : $"az exited with code {exit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// The replicas of a revision and their containers (<c>az containerapp replica list</c>).
    /// Throws when Azure can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<(string Name, IReadOnlyList<string> Containers)>> ListReplicasAsync(
        string appName, string revision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "replica", "list", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--revision", revision, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to list the replicas of '{appName}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.ValueKind != JsonValueKind.Array
            ? []
            :
            [
                .. doc.RootElement.EnumerateArray().Select(r => (
                    Name: AcaJson.Str(r, "name") ?? "",
                    Containers: (IReadOnlyList<string>)
                    [
                        .. r.TryGetProperty("properties", out var p) && p.TryGetProperty("containers", out var cs) && cs.ValueKind == JsonValueKind.Array
                            ? cs.EnumerateArray().Select(c => AcaJson.Str(c, "name")).OfType<string>()
                            : []
                    ]))
                    .Where(r => r.Name.Length > 0)
            ];
    }

    /// <summary>
    /// <c>az containerapp logs show --format json</c> of one container in one replica: the last
    /// <paramref name="tail"/> lines (0-300), then with <paramref name="follow"/> new lines until
    /// cancelled. Each line is a JSON object with the time and the text.
    /// </summary>
    public IAsyncEnumerable<ProcessOutputLine> StreamLogsAsync(
        string appName, string revision, string replica, string container, int tail, bool follow, CancellationToken ct = default)
    {
        var args = new List<string>
        {
            "containerapp", "logs", "show", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--revision", revision, "--replica", replica, "--container", container,
            "--type", "console", "--format", "json",
            "--tail", tail.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (follow)
        {
            args.AddRange(["--follow", "true"]);
        }

        // Logs can hold anything an app prints: never copy them into Deployify's own log.
        return _runner.StreamAsync(new ProcessSpec("az", BuildArgs([.. args])) { Sensitive = true }, ct);
    }

    // ── Rollout ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The app's latest and latest-ready revision, or null when the app doesn't exist. Throws
    /// when Azure can't be asked, so "unreachable" is never taken for "new app".
    /// </summary>
    public async Task<AcaAppStatus?> GetAppAsync(string appName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "show", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? null
                : throw new InvalidOperationException($"Failed to read Container App '{appName}': {output.Trim()}");
        }

        return AcaAppStatus.Parse(output);
    }

    // ── Data protection ───────────────────────────────────────────────────────

    /// <summary>
    /// The API version that has <c>runtime.dotnet</c>; the stable ones, which the containerapp commands use, don't. Aspire uses this one.
    /// </summary>
    private const string RuntimeApiVersion = "api-version=2025-10-02-preview";

    private string AppUrl(string appName)
        => $"/subscriptions/{(string.IsNullOrWhiteSpace(config.SubscriptionId) ? "{subscriptionId}" : config.SubscriptionId)}" +
           $"/resourceGroups/{config.ResourceGroup}/providers/Microsoft.App/containerApps/{App(appName)}";

    /// <summary>Whether Container Apps keeps the app's data protection keys; null when Azure says nothing of the app.</summary>
    internal async Task<AcaDataProtection?> GetDataProtectionAsync(string appName, CancellationToken ct = default)
    {
        var output = await RunOrThrowAsync($"read the data protection setting of '{appName}'", ct,
            ["rest", "--method", "get", "--url", AppUrl(appName), "--url-parameters", RuntimeApiVersion, "--output", "json"]);
        if (string.IsNullOrWhiteSpace(output) || System.Text.Json.Nodes.JsonNode.Parse(output)?["properties"] is not { } properties)
        {
            return null;
        }

        return new AcaDataProtection(
            properties["configuration"]?["runtime"]?["dotnet"]?["autoConfigureDataProtection"]?.ToString() == "true",
            properties["provisioningState"]?.ToString().ToLowerInvariant() is "inprogress" or "waiting",
            properties["latestRevisionName"]?.ToString() is { Length: > 0 } revision ? revision : null);
    }

    /// <summary>Changes only this setting of the app. Azure goes on with it after this returns.</summary>
    internal async Task SetDataProtectionAsync(string appName, bool enabled, CancellationToken ct = default)
    {
        // In a file: on Windows, az is a batch file, which takes the quotes out of JSON.
        var path = Path.Combine(Path.GetTempPath(), $"deployify-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(path,
                "{\"properties\":{\"configuration\":{\"runtime\":{\"dotnet\":{\"autoConfigureDataProtection\":" + (enabled ? "true" : "false") + "}}}}}", ct);
            await RunOrThrowAsync($"change the data protection setting of '{appName}'", ct,
                ["rest", "--method", "patch", "--url", AppUrl(appName), "--url-parameters", RuntimeApiVersion, "--body", $"@{path}", "--output", "none"]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>One revision's state, or null when it doesn't exist (yet).</summary>
    public async Task<AcaRevisionStatus?> GetRevisionAsync(string appName, string revision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "show", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--revision", revision, "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? null
                : throw new InvalidOperationException($"Failed to read revision '{revision}' of '{appName}': {output.Trim()}");
        }

        return AcaRevisionStatus.Parse(output);
    }

    /// <summary>
    /// Creates a new revision from an earlier one's template (<c>az containerapp revision copy</c>),
    /// which is how an app goes back to what it ran before.
    /// </summary>
    public async Task CopyRevisionAsync(string appName, string fromRevision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "copy", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--from-revision", fromRevision, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException(
                $"Failed to copy revision '{fromRevision}' of '{appName}': {output.Trim()}");
        }
    }

    // ── Registry and storage account ─────────────────────────────────────────

    private static string[] ManagedTags => ["--tags", $"{AcaOwnership.ManagedByTag}={AcaOwnership.ManagedByValue}"];

    /// <summary>Whether Deployify created the registry; null when this sign-in sees no registry of that name. Throws when Azure can't be asked.</summary>
    public async Task<bool?> IsRegistryManagedAsync(string registry, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("acr", "show", "--name", registry, "--query", "tags", "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output) ? null : throw new InvalidOperationException($"Failed to read the container registry '{registry}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "null" : output);
        return AcaJson.Str(doc.RootElement, AcaOwnership.ManagedByTag) == AcaOwnership.ManagedByValue;
    }

    /// <summary>
    /// Whether nobody in all of Azure has a registry (<c>acr</c>) or storage account (<c>storage account</c>) of this
    /// name. False also when Azure doesn't say, so what may exist is never created.
    /// </summary>
    public async Task<bool> IsNameFreeAsync(string kind, string name, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs([.. kind.Split(' '), "check-name", "--name", name, "--query", "nameAvailable", "--output", "tsv"]), ct);
        return exit == 0 && string.Equals(output.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates the registry in the apps' resource group: the cheapest tier, and no admin user, since apps pull with an identity.</summary>
    public Task CreateRegistryAsync(string registry, CancellationToken ct = default)
        => RunOrThrowAsync($"create the container registry '{registry}'", ct,
        [
            "acr", "create", "--name", registry, "--resource-group", config.ResourceGroup, "--location", config.Location,
            "--sku", "Basic", "--admin-enabled", "false", .. ManagedTags, "--output", "none"
        ]);

    /// <summary>Signs Docker (or Podman) in to the registry, for three hours. Returns null, or why it couldn't.</summary>
    public async Task<string?> LoginToRegistryAsync(string registry, bool podman, CancellationToken ct = default)
    {
        var result = await _runner.RunAsync(new ProcessSpec("az", BuildArgs("acr", "login", "--name", registry))
        {
            Log = logger, Env = podman ? new Dictionary<string, string?> { ["DOCKER_COMMAND"] = "podman" } : null
        }, ct);
        return result.Ok ? null : result.ErrorOrOutput.Trim();
    }

    /// <summary>Creates the storage account of the volumes' shares when it doesn't exist.</summary>
    public async Task EnsureStorageAccountAsync(CancellationToken ct = default)
    {
        var (account, group) = (AcaVolumes.Account(config), AcaVolumes.AccountGroup(config));
        var (exit, output) = await RunAsync(BuildArgs("storage", "account", "show", "--name", account, "--resource-group", group, "--output", "none"), ct);
        if (exit == 0 || !IsNotFound(output) && !output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase))
        {
            return; // it exists, or this sign-in may not look: what uses it next says what is wrong
        }

        if (!await IsNameFreeAsync("storage account", account, ct))
        {
            throw new InvalidOperationException(
                $"The storage account '{account}' for volumes isn't in resource group '{group}', and it can't be created: the name is taken. " +
                "If it is yours, name its resource group in aca.storageAccountResourceGroup; otherwise choose another name for aca.storageAccount.");
        }

        await EnsureGroupAsync(group, ct);
        logger.LogInformation("Creating storage account {Account} in {Group} for volumes.", account, group);
        await RunOrThrowAsync($"create the storage account '{account}'", ct,
        [
            // The account key has to work: Container Apps mounts Azure Files with nothing else.
            "storage", "account", "create", "--name", account, "--resource-group", group, "--location", config.Location,
            "--sku", "Standard_LRS", "--kind", "StorageV2", "--https-only", "true", "--min-tls-version", "TLS1_2",
            "--allow-blob-public-access", "false", "--allow-shared-key-access", "true", .. ManagedTags, "--output", "none"
        ]);
    }

    // ── The AppHost's Azure resources ───────────────────────────────────────────

    /// <summary>
    /// Deployify's deployments in a resource group's history, with what they gave back; none when the group doesn't
    /// exist. Throws when Azure can't be asked.
    /// </summary>
    internal async Task<IReadOnlyList<AcaModuleDeployment>> ListModuleDeploymentsAsync(string group, string? subscription, CancellationToken ct = default)
    {
        var (exit, output) = await RunSensitiveAsync(
        [
            "deployment", "group", "list", "--resource-group", group, "--query",
            "[?starts_with(name, 'deployify-')].{name:name, state:properties.provisioningState, time:properties.timestamp, outputs:properties.outputs}",
            "--output", "json"
        ], subscription, ct);
        if (exit != 0)
        {
            return output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase)
                ? []
                : throw new InvalidOperationException($"Failed to list the deployments in {group}: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "[]" : output);
        return [.. doc.RootElement.EnumerateArray().Select(d => new AcaModuleDeployment(
            AcaJson.Str(d, "name") ?? "", AcaJson.Str(d, "state") ?? "", AcaJson.Str(d, "time") ?? "", Outputs(d)))];
    }

    /// <summary>What one deployment gave back; empty for nothing.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> GetDeploymentOutputsAsync(string name, string group, string? subscription, CancellationToken ct = default)
    {
        var (exit, output) = await RunSensitiveAsync(
            ["deployment", "group", "show", "--name", name, "--resource-group", group, "--query", "{outputs:properties.outputs}", "--output", "json"], subscription, ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to read deployment {name} in {group}: {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return Outputs(doc.RootElement) ?? [];
    }

    /// <summary>Deploys a Bicep module, which creates and updates what is in it and waits until that is done.</summary>
    internal async Task<AcaModuleDeployment> DeployModuleAsync(
        string file, string name, string group, string? subscription, System.Text.Json.Nodes.JsonObject parameters, CancellationToken ct = default)
    {
        var values = new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, value) in parameters)
        {
            values[key] = new System.Text.Json.Nodes.JsonObject { ["value"] = value?.DeepClone() };
        }

        var path = Path.Combine(Path.GetTempPath(), $"deployify-{Guid.NewGuid():N}.parameters.json");
        try
        {
            await File.WriteAllTextAsync(path, "", ct);
            if (!OperatingSystem.IsWindows())
            {
                // Before the content: the values can be passwords.
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            await File.WriteAllTextAsync(path, new System.Text.Json.Nodes.JsonObject
            {
                ["$schema"] = "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
                ["contentVersion"] = "1.0.0.0",
                ["parameters"] = values
            }.ToJsonString(), new System.Text.UTF8Encoding(false), ct);
            var (exit, output) = await RunSensitiveAsync(
            [
                "deployment", "group", "create", "--name", name, "--resource-group", group, "--template-file", file,
                "--parameters", "@" + path, "--no-prompt", "true", "--output", "json"
            ], subscription, ct);
            if (exit != 0)
            {
                throw new InvalidOperationException(output.Trim());
            }

            using var doc = JsonDocument.Parse(output);
            var properties = doc.RootElement.GetProperty("properties");
            return new AcaModuleDeployment(name, AcaJson.Str(properties, "provisioningState") ?? "Succeeded", AcaJson.Str(properties, "timestamp") ?? "", Outputs(properties));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A deployment's <c>outputs</c>, by name in any case; text as it is, anything else as JSON.</summary>
    private static Dictionary<string, string>? Outputs(JsonElement e)
        => e.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Object
            ? outputs.EnumerateObject().Where(o => o.Value.TryGetProperty("value", out _)).ToDictionary(o => o.Name, o =>
            {
                var value = o.Value.GetProperty("value");
                return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            }, StringComparer.OrdinalIgnoreCase)
            : null;

    /// <summary>The Azure CLI fetches Bicep by itself, but not for several deployments at once.</summary>
    public async Task EnsureBicepAsync(CancellationToken ct = default)
    {
        var (exit, _) = await RunAsync(["bicep", "version"], ct);
        if (exit == 0)
        {
            return;
        }

        var (installed, output) = await RunAsync(["bicep", "install"], ct);
        if (installed != 0)
        {
            throw new InvalidOperationException($"The AppHost's Azure resources need Bicep, which 'az bicep install' could not install: {output.Trim()}");
        }
    }

    /// <summary>
    /// Creates the resource group when it's missing, tagged as Deployify's. One for an environment's Azure resources alone
    /// also gets that environment's tag, which lets destroy delete it; the apps' own group never does.
    /// </summary>
    public async Task EnsureGroupAsync(string group, CancellationToken ct = default)
    {
        var exists = await RunOrThrowAsync($"look up resource group '{group}'", ct, ["group", "exists", "--name", group, "--output", "tsv"]);
        if (string.Equals(exists.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        logger.LogInformation("Creating resource group {Group} in {Location}.", group, config.Location);
        List<string> tags = [$"{AcaOwnership.ManagedByTag}={AcaOwnership.ManagedByValue}"];
        if (config.DeployifyEnvironment is { Length: > 0 } env &&
            string.Equals(group, config.AzureGroup, StringComparison.OrdinalIgnoreCase) && !string.Equals(group, config.ResourceGroup, StringComparison.OrdinalIgnoreCase))
        {
            tags.Add($"{AcaOwnership.EnvironmentTag}={env}");
        }

        await RunOrThrowAsync($"create resource group '{group}'", ct,
            ["group", "create", "--name", group, "--location", config.Location, "--tags", .. tags, "--output", "none"]);
    }

    /// <summary>Whether the resource group exists, and its ownership tags. Throws when Azure can't be asked.</summary>
    public async Task<(bool Exists, bool Managed, string? Environment)> GetGroupOwnershipAsync(string group, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("group", "show", "--name", group, "--query", "tags", "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output) || output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase)
                ? (false, false, null)
                : throw new InvalidOperationException($"Failed to read resource group '{group}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "null" : output);
        return (true, AcaJson.Str(doc.RootElement, AcaOwnership.ManagedByTag) == AcaOwnership.ManagedByValue, AcaJson.Str(doc.RootElement, AcaOwnership.EnvironmentTag));
    }

    /// <summary>Deletes a resource group and everything in it, without waiting until Azure is done.</summary>
    public Task DeleteGroupAsync(string group, CancellationToken ct = default)
        => RunOrThrowAsync($"delete resource group '{group}'", ct, ["group", "delete", "--name", group, "--yes", "--no-wait"]);

    /// <summary>A user-assigned managed identity, or null when it (or its resource group) doesn't exist.</summary>
    internal async Task<AcaManagedIdentity?> GetIdentityAsync(string name, string group, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs("identity", "show", "--name", name, "--resource-group", group, "--output", "json"), ct);
        return exit == 0 ? ParseIdentity(output)
            : IsNotFound(output) || output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase) ? null
            : throw new InvalidOperationException($"Failed to read the identity '{name}': {output.Trim()}");
    }

    internal async Task<AcaManagedIdentity> CreateIdentityAsync(string name, string group, CancellationToken ct = default)
        => ParseIdentity(await RunOrThrowAsync($"create the identity '{name}'", ct,
            ["identity", "create", "--name", name, "--resource-group", group, "--output", "json"]));

    private static AcaManagedIdentity ParseIdentity(string json)
    {
        using var doc = JsonDocument.Parse(json);
        string Text(string name) => doc.RootElement.GetProperty(name).GetString()!;
        return new AcaManagedIdentity(Text("id"), Text("clientId"), Text("principalId"), Text("name"));
    }

    /// <summary>What a deployment prints can hold connection strings, so it isn't logged.</summary>
    private async Task<(int ExitCode, string Output)> RunSensitiveAsync(string[] command, string? subscription, CancellationToken ct)
    {
        var result = await _runner.RunAsync(new ProcessSpec("az", AzureCliArgs.WithSubscription(command, subscription ?? config.SubscriptionId)) { Sensitive = true }, ct);
        return (result.ExitCode, result.ExitCode == 0 ? result.Output : result.ErrorOrOutput);
    }

    // ── Custom domains ────────────────────────────────────────────────────────

    /// <summary>What an app's custom domains need to know of it, or null when it doesn't exist. Throws when Azure can't be asked.</summary>
    public async Task<AcaDomainHost?> GetDomainHostAsync(string appName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "show", "--name", App(appName), "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? null
                : throw new InvalidOperationException($"Failed to read Container App '{appName}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        var properties = doc.RootElement.GetProperty("properties");
        var ingress = properties.TryGetProperty("configuration", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("ingress", out var i) ? i : default;
        return new AcaDomainHost(doc.RootElement.GetProperty("id").GetString()!, AcaJson.Str(ingress, "fqdn"),
            AcaJson.Str(properties, "customDomainVerificationId"), AcaBoundDomain.Parse(ingress));
    }

    /// <summary>Azure's look at a domain's DNS records, for the app with <paramref name="appId"/>. The CLI has no command of its own for it.</summary>
    public async Task<AcaHostnameAnalysis> AnalyzeHostnameAsync(string appId, string hostname, CancellationToken ct = default)
        => AcaHostnameAnalysis.Parse(await RunOrThrowAsync($"check the DNS records of '{hostname}'", ct,
        [
            // The parameters apart from the URL: on Windows, az is a batch file, in which an & would end the command.
            "rest", "--method", "post", "--url", $"{appId}/listCustomHostNameAnalysis",
            "--url-parameters", "api-version=2024-03-01", $"customHostname={hostname}", "--output", "json"
        ]));

    /// <summary>The Container Apps environment's IP address, which the A record of a domain's root names.</summary>
    public async Task<string> GetEnvironmentIpAsync(CancellationToken ct = default)
        => (await RunOrThrowAsync($"read the IP address of Container Apps environment '{config.EnvironmentName}'", ct,
        [
            "containerapp", "env", "show", "--name", config.EnvironmentName, "--resource-group", config.ResourceGroup,
            "--query", "properties.staticIp", "--output", "tsv"
        ])).Trim();

    /// <summary>Puts a domain on the app, without a certificate yet.</summary>
    public Task AddHostnameAsync(string appName, string hostname, CancellationToken ct = default)
        => RunOrThrowAsync($"add the domain '{hostname}' to '{appName}'", ct,
        [
            "containerapp", "hostname", "add", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--hostname", hostname, "--output", "none"
        ]);

    /// <summary>
    /// Binds a certificate to the app's domain, and adds the domain when the app doesn't have it. Without
    /// <paramref name="certificate"/>, the environment's free one for this domain, which is asked for when there is none; that waits
    /// until Azure has checked the domain the way <paramref name="validation"/> says.
    /// </summary>
    public Task BindHostnameAsync(string appName, string hostname, string? certificate, string? validation, CancellationToken ct = default)
        => RunOrThrowAsync($"bind a certificate to '{hostname}'", ct,
        [
            "containerapp", "hostname", "bind", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--hostname", hostname, "--environment", config.EnvironmentName,
            .. certificate is null ? new[] { "--validation-method", validation! } : ["--certificate", certificate], "--output", "none"
        ]);

    // ── Canary and blue-green ────────────────────────────────────────────────

    /// <summary>Sets the ingress traffic split (<c>az containerapp ingress traffic set --revision-weight</c>).</summary>
    public async Task SetTrafficAsync(string appName, IReadOnlyDictionary<string, int> weights, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
        [
            "containerapp", "ingress", "traffic", "set", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--revision-weight", .. weights.Select(w => $"{w.Key}={w.Value.ToString(CultureInfo.InvariantCulture)}"),
            "--output", "none"
        ]), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to set the traffic of '{appName}': {output.Trim()}");
        }
    }

    /// <summary>Gives <paramref name="revision"/> a label, which makes it reachable at <c>{app}---{label}.…</c>.</summary>
    public async Task AddLabelAsync(string appName, string label, string revision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "label", "add", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--label", label, "--revision", revision, "--no-prompt", "--yes", "--output", "none"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to label revision '{revision}' of '{appName}': {output.Trim()}");
        }
    }

    /// <summary>Removes a label; a label that isn't there is not an error.</summary>
    public async Task RemoveLabelAsync(string appName, string label, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "label", "remove", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--label", label, "--output", "none"), ct);
        if (exit != 0 && !output.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
            !output.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Failed to remove label '{label}' of '{appName}': {output.Trim()}");
        }
    }

    /// <summary>Deactivates a revision: it stops running but can still be copied or activated again.</summary>
    public async Task DeactivateRevisionAsync(string appName, string revision, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "revision", "deactivate", "--name", App(appName), "--resource-group", config.ResourceGroup,
            "--revision", revision, "--output", "none"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to deactivate revision '{revision}' of '{appName}': {output.Trim()}");
        }
    }

    // ── Jobs (run-once and scheduled) ───────────────────────────────────────────────────────

    /// <summary>Creates or updates a Container Apps job from its spec, tagged as Deployify's. Returns its resource ID.</summary>
    public async Task<string> DeployJobAsync(string jobSpecPath, string jobName, CancellationToken ct = default)
    {
        var (showExit, _) = await RunAsync(BuildArgs(
            "containerapp", "job", "show", "--name", App(jobName), "--resource-group", config.ResourceGroup, "--output", "none"), ct);
        var args = showExit == 0
            ? BuildArgs("containerapp", "job", "update", "--name", App(jobName), "--resource-group", config.ResourceGroup,
                "--yaml", jobSpecPath, "--output", "json")
            : BuildArgs("containerapp", "job", "create", "--name", App(jobName), "--resource-group", config.ResourceGroup,
                "--environment", config.EnvironmentName, "--yaml", jobSpecPath, "--output", "json");
        var (exit, output) = await RunAsync(args, ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to deploy Container Apps job '{jobName}': {output.Trim()}");
        }

        string id;
        try
        {
            using var doc = JsonDocument.Parse(output);
            id = doc.RootElement.GetProperty("id").GetString()!;
        }
        catch
        {
            return $"{config.ResourceGroup}/{jobName}";
        }

        await TagAppAsync(jobName, id, ct);
        return id;
    }

    /// <summary>
    /// Whether a job of this name exists, and its ownership tags (see <see cref="AcaOwnership"/>).
    /// Throws when Azure can't be asked.
    /// </summary>
    public async Task<(bool Exists, bool Managed, string? Environment)> GetJobOwnershipAsync(string jobName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "show", "--name", App(jobName), "--resource-group", config.ResourceGroup,
            "--query", "tags", "--output", "json"), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? (false, false, null)
                : throw new InvalidOperationException($"Failed to read the Container Apps job '{jobName}': {output.Trim()}");
        }

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(output) ? "null" : output);
            var tags = doc.RootElement;
            string? Tag(string name)
                => tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()
                    : null;
            return (true, Tag(AcaOwnership.ManagedByTag) == AcaOwnership.ManagedByValue, Tag(AcaOwnership.EnvironmentTag));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Could not read the tags of the Container Apps job '{jobName}': {ex.Message}", ex);
        }
    }

    /// <summary>What starts an existing job: <c>Manual</c>, <c>Schedule</c> or <c>Event</c>; empty when Azure doesn't say.</summary>
    public async Task<string> GetJobTriggerAsync(string jobName, CancellationToken ct = default)
        => (await RunOrThrowAsync($"read the trigger of the Container Apps job '{jobName}'", ct,
            ["containerapp", "job", "show", "--name", App(jobName), "--resource-group", config.ResourceGroup,
             "--query", "properties.configuration.triggerType", "--output", "tsv"])).Trim();

    /// <summary>
    /// The jobs of this prefix in the resource group, tagged or not (see <see cref="AcaOwnership.ParseJobs"/>).
    /// Throws when Azure can't be asked.
    /// </summary>
    public async Task<IReadOnlyList<(AcaManagedApp Job, bool Managed)>> ListJobsAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "list", "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            return output.Contains("ResourceGroupNotFound", StringComparison.OrdinalIgnoreCase)
                ? []
                : throw new InvalidOperationException($"Failed to list Container Apps jobs in {config.ResourceGroup}: {output.Trim()}");
        }

        try
        {
            return AcaOwnership.ParseJobs(output, config.AppPrefix);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Could not read the Container Apps jobs in {config.ResourceGroup}: {ex.Message}", ex);
        }
    }

    /// <summary>Deletes the job, with its executions' history. A job that is already gone is fine.</summary>
    public async Task DeleteJobAsync(string jobName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "delete", "--name", App(jobName), "--resource-group", config.ResourceGroup, "--yes"), ct);
        if (exit != 0 && !IsNotFound(output))
        {
            throw new InvalidOperationException($"Failed to delete Container Apps job '{jobName}': {output.Trim()}");
        }
    }

    /// <summary>Starts one execution of the job (<c>containerapp job start</c>) and returns its name.</summary>
    public async Task<string> StartJobAsync(string jobName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "start", "--name", App(jobName), "--resource-group", config.ResourceGroup, "--output", "json"), ct);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Failed to start Container Apps job '{jobName}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } n
            ? n
            : throw new InvalidOperationException($"Azure started job '{jobName}' but named no execution.");
    }

    /// <summary>
    /// An execution's status: Running, Processing, Succeeded, Failed, Degraded, Stopped or
    /// Unknown; null when Azure doesn't know the execution.
    /// </summary>
    public async Task<string?> GetJobExecutionStatusAsync(string jobName, string execution, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "execution", "show", "--name", App(jobName), "--resource-group", config.ResourceGroup,
            "--job-execution-name", execution, "--output", "json"), ct);
        if (exit != 0)
        {
            if (IsNotFound(output))
            {
                return null;
            }

            throw new InvalidOperationException($"Could not read execution {execution} of job '{jobName}': {output.Trim()}");
        }

        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.TryGetProperty("properties", out var p) && p.TryGetProperty("status", out var s)
            ? s.GetString()
            : null;
    }

    /// <summary>Stops a running execution (<c>containerapp job stop</c>).</summary>
    public async Task StopJobExecutionAsync(string jobName, string execution, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "job", "stop", "--name", App(jobName), "--resource-group", config.ResourceGroup,
            "--job-execution-name", execution, "--output", "none"), ct);
        if (exit != 0 && !IsNotFound(output))
        {
            throw new InvalidOperationException($"Could not stop execution {execution} of job '{jobName}': {output.Trim()}");
        }
    }

    public async Task DeleteAppAsync(string appName, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(
            "containerapp", "delete", "--name", App(appName), "--resource-group", config.ResourceGroup, "--yes"), ct);
        if (exit != 0 && !IsNotFound(output))
        {
            throw new InvalidOperationException($"Failed to delete Container App '{appName}': {output.Trim()}");
        }
    }

    // ── System-assigned identity ──────────────────────────────────────────────

    /// <summary>
    /// Whether the app (or the job) exists, and the principal ID of its system-assigned identity:
    /// null when it has none. Throws when Azure can't be asked.
    /// </summary>
    public async Task<(bool Exists, string? PrincipalId)> GetSystemIdentityAsync(string name, bool job, CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(BuildArgs(Kind(job,
            "show", "--name", App(name), "--resource-group", config.ResourceGroup,
            "--query", "identity.principalId", "--output", "tsv")), ct);
        if (exit != 0)
        {
            return IsNotFound(output)
                ? (false, null)
                : throw new InvalidOperationException($"Failed to read the identity of '{name}': {output.Trim()}");
        }

        var principal = output.Trim();
        return (true, principal.Length == 0 ? null : principal);
    }

    /// <summary>Gives an existing app (or job) a system-assigned identity; returns its principal ID.</summary>
    public async Task<string> AssignSystemIdentityAsync(string name, bool job, CancellationToken ct = default)
    {
        await RunOrThrowAsync($"give '{name}' a system-assigned identity", ct, Kind(job,
            "identity", "assign", "--name", App(name), "--resource-group", config.ResourceGroup,
            "--system-assigned", "--output", "none"));
        return (await GetSystemIdentityAsync(name, job, ct)).PrincipalId
               ?? throw new InvalidOperationException($"Azure reported no system-assigned identity on '{name}' after assigning one.");
    }

    /// <summary>The resource ID of the container registry named <paramref name="registry"/>.</summary>
    public async Task<string> GetRegistryIdAsync(string registry, CancellationToken ct = default)
        => (await RunOrThrowAsync($"find the container registry '{registry}'", ct,
            ["acr", "show", "--name", registry, "--query", "id", "--output", "tsv"])).Trim();

    /// <summary>
    /// The vault's resource ID, whether it uses Azure RBAC (or access policies), and the object IDs that
    /// have an access policy.
    /// </summary>
    public async Task<(string Id, bool Rbac, IReadOnlyList<string> Policies)> GetKeyVaultAccessAsync(
        string vault, CancellationToken ct = default)
    {
        var output = await RunOrThrowAsync($"find the key vault '{vault}'", ct,
            ["keyvault", "show", "--name", vault,
             "--query", "{id:id, rbac:properties.enableRbacAuthorization, policies:properties.accessPolicies[].objectId}",
             "--output", "json"]);
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            var policies = root.TryGetProperty("policies", out var p) && p.ValueKind == JsonValueKind.Array
                ? p.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToList()
                : [];
            return (root.GetProperty("id").GetString()!,
                root.TryGetProperty("rbac", out var rbac) && rbac.ValueKind == JsonValueKind.True, policies);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Could not read the key vault '{vault}': {ex.Message}");
        }
    }

    /// <summary>Whether the principal has <paramref name="role"/> on <paramref name="scope"/> or a scope above it.</summary>
    public async Task<bool> HasRoleAsync(string principalId, string role, string scope, CancellationToken ct = default)
    {
        var output = await RunOrThrowAsync($"list the role assignments on {scope}", ct,
            ["role", "assignment", "list", "--assignee-object-id", principalId, "--role", role, "--scope", scope,
             "--include-inherited", "--query", "length(@)", "--output", "tsv"]);
        return int.TryParse(output.Trim(), out var count) && count > 0;
    }

    public Task GrantRoleAsync(string principalId, string role, string scope, CancellationToken ct = default)
        => RunOrThrowAsync($"assign the role {role}", ct,
            ["role", "assignment", "create", "--assignee-object-id", principalId, "--assignee-principal-type", "ServicePrincipal",
             "--role", role, "--scope", scope, "--output", "none"]);

    /// <summary>For a vault that uses access policies: lets the principal read secrets.</summary>
    public Task AllowSecretReadsAsync(string vault, string principalId, CancellationToken ct = default)
        => RunOrThrowAsync($"add an access policy to the key vault '{vault}'", ct,
            ["keyvault", "set-policy", "--name", vault, "--object-id", principalId, "--secret-permissions", "get", "--output", "none"]);

    private static string[] Kind(bool job, params string[] rest)
        => job ? ["containerapp", "job", .. rest] : ["containerapp", .. rest];

    private static bool IsNotFound(string output)
        => output.Contains("ResourceNotFound", StringComparison.OrdinalIgnoreCase) ||
           output.Contains("was not found", StringComparison.OrdinalIgnoreCase) ||
           output.Contains("could not be found", StringComparison.OrdinalIgnoreCase);

    // ── Private helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Appends the subscription when one is configured. It must come after the command:
    /// <c>az --subscription X containerapp list</c> makes az read X as the command name.
    /// (An empty value used to produce a bare "--subscription" with no argument. "--tenant"
    /// isn't accepted by containerapp commands; the tenant comes from `az login`.)
    /// </summary>
    internal IReadOnlyList<string> BuildArgs(params string[] command)
        => AzureCliArgs.WithSubscription(command, config.SubscriptionId);

    /// <summary>The subscription the Azure CLI is logged in to, or null.</summary>
    public async Task<string?> GetCurrentSubscriptionAsync(CancellationToken ct = default)
    {
        var (exit, output) = await RunAsync(["account", "show", "--query", "id", "--output", "tsv"], ct);
        var id = output.Trim();
        return exit == 0 && id.Length > 0 && !id.Contains(' ') ? id : null;
    }

    private async Task<(int ExitCode, string Output)> RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await _runner.RunAsync(new ProcessSpec("az", args) { Log = logger }, ct);
        return (result.ExitCode, result.Output);
    }
}
