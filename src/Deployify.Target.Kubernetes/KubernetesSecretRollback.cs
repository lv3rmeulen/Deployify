using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Kubernetes;

// A rollback puts back the values of the secrets that live outside the cluster: Vault's KV entry
// and Key Vault's secrets. Both keep their versions, so the journal records version ids only,
// never a value, and a rollback in a later run can restore them too. The old values are written
// back as the newest version, since the pods read the latest one.
public sealed partial class KubernetesDeploymentTarget
{
    /// <summary>Journal key: the KV v2 version of the service's Vault entry before the rollout.</summary>
    internal const string VaultVersionKey = "vaultVersion";

    /// <summary>Journal key: the Key Vault version id of each of the service's secrets before the rollout, as JSON.</summary>
    internal const string KeyVaultVersionsKey = "keyVaultVersions";

    /// <summary>
    /// Records in <paramref name="data"/> the version of each secret that <paramref name="svc"/> reads
    /// from Vault or Key Vault. A backend that can't be read is skipped with a warning: the rollout
    /// goes on, and its rollback won't restore those values.
    /// </summary>
    internal async Task CaptureSecretVersionsAsync(
        KubernetesServiceManifest svc, EnvironmentConfig config, IDictionary<string, string> data, CancellationToken ct)
    {
        try
        {
            if (svc.UsesVaultAgent)
            {
                using var client = VaultClientFactory(config.Secrets.Vault);
                var entry = await client.ReadKvAsync(svc.VaultMount, svc.VaultPath!, ct);
                if (entry.Version > 0)
                {
                    data[VaultVersionKey] = entry.Version.ToString(CultureInfo.InvariantCulture);
                }
            }
            else if (svc.UsesKeyVaultCsi)
            {
                var client = KeyVaultClientFactory(svc.KeyVault!);
                var vaultName = KeyVaultSecrets.VaultName(svc.KeyVault!);
                var versions = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var name in svc.KeyVaultObjectNames.Values)
                {
                    if (await client.GetSecretAsync(vaultName, name, ct) is { } secret)
                    {
                        versions[name] = secret.Version;
                    }
                }

                if (versions.Count > 0)
                {
                    data[KeyVaultVersionsKey] = JsonSerializer.Serialize(versions);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not read the secret versions of {Name} ({Message}); a rollback will not restore them.",
                svc.ServiceName, ex.Message);
        }
    }

    /// <summary>
    /// Writes back the Vault and Key Vault values that <see cref="CaptureSecretVersionsAsync"/> recorded,
    /// where they changed since. Returns true when anything was written, so the pods must restart to
    /// read the old values. Throws when a recorded version is gone, as a rollback that can't put the
    /// secrets back hasn't rolled back.
    /// </summary>
    internal async Task<bool> RestoreSecretVersionsAsync(
        EnvironmentConfig config, KubernetesTargetConfig cfg, ServiceSnapshot snapshot, CancellationToken ct)
    {
        var service = snapshot.ServiceName;
        var changed = false;

        if (snapshot.Data.TryGetValue(VaultVersionKey, out var rawVersion) &&
            int.TryParse(rawVersion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version))
        {
            var vault = config.Secrets.Vault;
            var path = KubernetesManifestGenerator.VaultServicePath(vault, cfg, service);
            using var client = VaultClientFactory(vault);
            var current = await client.ReadKvAsync(vault.Mount, path, ct);
            if (current.Version != version)
            {
                var old = await client.ReadKvVersionAsync(vault.Mount, path, version, ct);
                if (old.Version == 0)
                {
                    throw new InvalidOperationException(
                        $"Vault entry {vault.Mount}/{path} no longer has version {version}, so its secrets can't be restored.");
                }

                // Checked against the version just read, so a write made meanwhile fails instead of being lost.
                var restored = await client.WriteKvAsync(vault.Mount, path, old.Data, current.Version, ct);
                logger.LogInformation("Restored the Vault secrets of {Name} to version {Version}'s values (now version {Restored}).",
                    service, version, restored);
                changed = true;
            }
        }

        if (snapshot.Data.TryGetValue(KeyVaultVersionsKey, out var rawVersions) &&
            JsonSerializer.Deserialize<Dictionary<string, string>>(rawVersions) is { Count: > 0 } versions)
        {
            var keyVault = config.Secrets.KeyVault;
            var client = KeyVaultClientFactory(keyVault);
            var vaultName = KeyVaultSecrets.VaultName(keyVault);
            var tags = new Dictionary<string, string>
            {
                [KeyVaultSecrets.StoreTag] = KubernetesManifestGenerator.KeyVaultPrefix(keyVault, cfg),
                [KeyVaultSecrets.AppTag] = service
            };
            foreach (var (name, id) in versions.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if ((await client.GetSecretAsync(vaultName, name, ct))?.Version == id)
                {
                    continue;
                }

                var old = await client.GetSecretVersionAsync(vaultName, name, id, ct)
                          ?? throw new InvalidOperationException($"Key Vault secret {name} no longer has version {id}, so it can't be restored.");
                await client.SetSecretAsync(vaultName, name, old.Value.Reveal(), tags, ct);
                logger.LogInformation("Restored Key Vault secret {Name} to version {Version}'s value.", name, id);
                changed = true;
            }
        }

        return changed;
    }
}
