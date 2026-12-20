using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;

namespace Deployify.Target.Kubernetes;

// plan and diff compare the generated files with the cluster, but only an Inline service's
// secrets are in those files. The other backends keep them in a Secret applied out of band, in
// Vault or in Key Vault, where apply writes them, and restarts the pods, without the files
// changing. So plan reads them where apply would write them, and names what would change.
public sealed partial class KubernetesDeploymentTarget
{
    /// <summary>
    /// How <see cref="SyncSecretsAsync"/> (or, for Inline, applying the Secret) would change the
    /// service's secret values, one line per key, naming keys and never values; null when nothing
    /// would change. Throws when the backend can't be read. With <paramref name="includeInline"/>
    /// false the Inline Secret is left to the caller (Helm's chart holds it).
    /// </summary>
    internal async Task<string?> DescribeSecretChangeAsync(
        KubernetesServiceManifest svc, EnvironmentConfig config, IKubernetesSecretClient cluster, CancellationToken ct,
        bool includeInline = true)
    {
        if (!svc.HasSecret)
        {
            return null;
        }

        if (svc.WritesSecretManifest)
        {
            return includeInline ? await KubernetesOwnedSecret.DescribeInlineChangeAsync(cluster, svc, ct) : null;
        }

        var lines = new List<string>();
        if (svc.UsesKeyVaultCsi)
        {
            // Values go to the vault; the CSI driver keeps the {service}-secrets Secret in step.
            var keyVault = svc.KeyVault!;
            var client = KeyVaultClientFactory(keyVault);
            var vaultName = KeyVaultSecrets.VaultName(keyVault);
            var data = svc.SecretData;
            foreach (var (id, name) in svc.KeyVaultObjectNames.OrderBy(o => o.Key, StringComparer.Ordinal))
            {
                var current = await client.GetSecretAsync(vaultName, name, ct);
                if (current is null)
                {
                    lines.Add($"+ Key Vault secret {name}: created ({id})");
                }
                else if (!current.Value.Equals(data[id]))
                {
                    lines.Add($"~ Key Vault secret {name}: {id} changed");
                }
            }
        }
        else if (svc.UsesSecretRefs)
        {
            // KubernetesSecret, and containers under Vault: a Secret Deployify applies itself.
            if (await KubernetesOwnedSecret.DescribeChangeAsync(cluster, svc.Namespace,
                    KubernetesManifestGenerator.SecretName(svc), svc.SecretData, ct) is { } change)
            {
                lines.Add(change);
            }
        }
        else if (svc.UsesVaultAgent)
        {
            using var client = VaultClientFactory(config.Secrets.Vault);
            var current = await client.ReadKvAsync(svc.VaultMount, svc.VaultPath!, ct);
            lines.AddRange(KubernetesOwnedSecret.KeyChanges(
                $"Vault {svc.VaultMount}/{svc.VaultPath}", svc.SecretData, current.Version > 0 ? current.Data : null));
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }
}
