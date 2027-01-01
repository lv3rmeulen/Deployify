using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The system-assigned identity, which is the default for pulling from ACR (no <c>acrIdentityResourceId</c>)
/// and for reading Key Vault secrets (no <c>keyVault.identityResourceId</c>). It only exists once the app
/// does, and the app's first revision already pulls its image and reads its secrets with it, so creating
/// the app from its spec could never work. Instead, a new app is first created running a public placeholder
/// image with nothing to pull or read; its identity then gets <c>AcrPull</c> on the registry and read access
/// to the vault's secrets, and only then is the app deployed from its spec. The same goes for a job.
/// </summary>
public sealed partial class AcaDeploymentTarget
{
    /// <summary>A public image that needs no registry credentials, the one <c>az containerapp up</c> starts with.</summary>
    internal const string PlaceholderImage = "mcr.microsoft.com/k8se/quickstart:latest";

    /// <summary>Once a year, on January 1.</summary>
    internal const string PlaceholderSchedule = "0 0 1 1 *";

    internal const string AcrPullRole = "AcrPull";

    internal const string KeyVaultSecretsUserRole = "Key Vault Secrets User";

    /// <summary>
    /// Waits before the deploy is tried again after access was just granted, which takes a few minutes to
    /// reach everywhere. Replaced in tests.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> GrantDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan[] GrantRetryDelays =
        [TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90)];

    /// <summary>Registry and vault IDs, looked up once per process.</summary>
    private readonly ConcurrentDictionary<string, Task<string>> _registryIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// When the app's spec uses the system-assigned identity: makes sure the app (or job) has one, and that it
    /// may pull from the registry and read the vault's secrets. Returns true when it granted access just now.
    /// Access it can't check or grant is a warning: the deploy then says whether it was needed.
    /// </summary>
    private async Task<bool> EnsureSystemIdentityAsync(
        AcaApp app, EnvironmentConfig config, AcaTargetConfig cfg, AcaCliClient client, string specPath, bool job,
        CancellationToken ct)
    {
        var keyVault = config.Secrets.Backend == SecretBackendType.KeyVault ? config.Secrets.KeyVault : null;
        var forRegistry = cfg.AcrLoginServer is not null && cfg.AcrIdentityResourceId is null;
        var forSecrets = keyVault is not null && app.SecretEnv.Count > 0 && keyVault.IdentityResourceId is null;
        if (!forRegistry && !forSecrets)
        {
            return false;
        }

        var what = job ? "job" : "Container App";
        var (exists, principal) = await client.GetSystemIdentityAsync(app.Name, job, ct);
        if (principal is null)
        {
            if (exists)
            {
                principal = await client.AssignSystemIdentityAsync(app.Name, job, ct);
                logger.LogInformation("Gave the {What} '{Name}' a system-assigned identity.", what, app.Name);
            }
            else
            {
                var placeholder = await WritePlaceholderSpecAsync(specPath, app.Name, job, ct);
                try
                {
                    _ = job
                        ? await client.DeployJobAsync(placeholder, app.Name, ct)
                        : await client.DeployAppAsync(placeholder, app.Name, specHash: null, ct);
                }
                finally
                {
                    File.Delete(placeholder);
                }

                principal = (await client.GetSystemIdentityAsync(app.Name, job, ct)).PrincipalId
                            ?? throw new InvalidOperationException($"Azure reported no system-assigned identity on '{app.Name}'.");
                logger.LogInformation(
                    "Created the {What} '{Name}' with a placeholder image, so its system-assigned identity exists before it pulls or reads secrets with it.",
                    what, app.Name);
            }
        }

        var granted = false;
        if (forRegistry)
        {
            var registry = cfg.AcrLoginServer!.Split('.')[0];
            granted |= await GrantAsync(app.Name, $"pull from {cfg.AcrLoginServer}", "acrIdentityResourceId", async () =>
            {
                var scope = await Cached($"acr:{registry}", () => client.GetRegistryIdAsync(registry, ct));
                if (await client.HasRoleAsync(principal, AcrPullRole, scope, ct))
                {
                    return false;
                }

                await client.GrantRoleAsync(principal, AcrPullRole, scope, ct);
                return true;
            });
        }

        if (forSecrets)
        {
            var vault = KeyVaultSecrets.VaultName(keyVault!);
            granted |= await GrantAsync(app.Name, $"read secrets in the key vault {vault}", "secrets.keyVault.identityResourceId", async () =>
            {
                // Not cached: the access policies change as apps are given access.
                var (scope, rbac, policies) = await client.GetKeyVaultAccessAsync(vault, ct);
                if (!rbac)
                {
                    if (policies.Contains(principal, StringComparer.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    await client.AllowSecretReadsAsync(vault, principal, ct);
                    return true;
                }

                if (await client.HasRoleAsync(principal, KeyVaultSecretsUserRole, scope, ct))
                {
                    return false;
                }

                await client.GrantRoleAsync(principal, KeyVaultSecretsUserRole, scope, ct);
                return true;
            });
        }

        return granted;
    }

    private Task<string> Cached(string key, Func<Task<string>> lookup)
    {
        var task = _registryIds.GetOrAdd(key, _ => lookup());
        if (task.IsFaulted || task.IsCanceled)
        {
            _registryIds.TryRemove(new(key, task));
        }

        return task;
    }

    private async Task<bool> GrantAsync(string app, string access, string setting, Func<Task<bool>> grant)
    {
        try
        {
            if (!await grant())
            {
                return false;
            }

            logger.LogInformation("Let the system-assigned identity of '{Name}' {Access}.", app, access);
            return true;
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(
                "Could not make sure that the system-assigned identity of '{Name}' may {Access} ({Message}). Grant it that " +
                "access yourself, or set {Setting} to a user-assigned identity that has it.", app, access, ex.Message, setting);
            return false;
        }
    }

    /// <summary>
    /// Deploys; when access was just granted, tries again a few times while it reaches everywhere.
    /// </summary>
    private async Task<T> DeployGrantedAsync<T>(string name, bool granted, Func<Task<T>> deploy, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await deploy();
            }
            catch (InvalidOperationException ex) when (granted && attempt < GrantRetryDelays.Length)
            {
                logger.LogInformation(
                    "Deploying '{Name}' failed ({Message}); access was granted just now and can take a few minutes to " +
                    "take effect, so it is tried again in {Seconds} s.", name, ex.Message.Split('\n')[0], GrantRetryDelays[attempt].TotalSeconds);
                await GrantDelay(GrantRetryDelays[attempt], ct);
            }
        }
    }

    /// <summary>
    /// A temp spec of the app (or job) in <paramref name="specPath"/> with its identity, but running
    /// <see cref="PlaceholderImage"/>: no registry, secrets, env, ingress, volumes or Dapr, at most one replica.
    /// </summary>
    internal static async Task<string> WritePlaceholderSpecAsync(string specPath, string service, bool job, CancellationToken ct)
    {
        var spec = JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct))!.AsObject();
        var properties = spec["properties"]?.AsObject() ?? throw new InvalidOperationException($"{specPath} has no properties.");
        var container = properties["template"]?["containers"]?[0];

        var placeholderProperties = new JsonObject();
        if (properties["environmentId"] is { } environmentId)
        {
            placeholderProperties["environmentId"] = environmentId.DeepClone();
        }

        var configuration = new JsonObject();
        if (job)
        {
            foreach (var key in new[] { "triggerType", "replicaTimeout", "replicaRetryLimit", "manualTriggerConfig", "scheduleTriggerConfig" })
            {
                if (properties["configuration"]?[key] is { } value)
                {
                    configuration[key] = value.DeepClone();
                }
            }

            // A schedule that won't start the placeholder in the moment until the real job replaces it.
            if (configuration["scheduleTriggerConfig"] is JsonObject schedule)
            {
                schedule["cronExpression"] = PlaceholderSchedule;
            }
        }
        else
        {
            configuration["activeRevisionsMode"] = "Single";
        }

        placeholderProperties["configuration"] = configuration;
        var template = new JsonObject
        {
            ["containers"] = new JsonArray(new JsonObject
            {
                ["name"] = container?["name"]?.GetValue<string>() ?? "placeholder",
                ["image"] = PlaceholderImage,
                ["resources"] = new JsonObject { ["cpu"] = 0.25, ["memory"] = "0.5Gi" }
            })
        };
        if (!job)
        {
            template["scale"] = new JsonObject { ["minReplicas"] = 0, ["maxReplicas"] = 1 };
        }

        placeholderProperties["template"] = template;

        var placeholder = new JsonObject();
        foreach (var key in new[] { "location", "name", "type", "identity" })
        {
            if (spec[key] is { } value)
            {
                placeholder[key] = value.DeepClone();
            }
        }

        placeholder["properties"] = placeholderProperties;

        var path = Path.Combine(Path.GetTempPath(), $"deployify-{service}-{Guid.NewGuid():N}.placeholder.json");
        await File.WriteAllTextAsync(path, placeholder.ToJsonString(), new System.Text.UTF8Encoding(false), ct);
        return path;
    }
}
