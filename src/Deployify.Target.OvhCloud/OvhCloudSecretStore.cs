using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.OvhCloud;

/// <summary>
/// The Kubernetes Secret store, connected to the cluster when it's first used rather than when it's
/// made. <see cref="ISecretStoreProvider.CreateSecretStore"/> is synchronous and takes no
/// cancellation token; connecting can wait minutes for a cluster that isn't ready, and blocking on
/// it there couldn't be stopped with Ctrl+C. Each call here passes its own token on.
/// </summary>
internal sealed class OvhCloudSecretStore(OvhCloudDeploymentTarget target, EnvironmentConfig config, ILogger logger)
    : ISecretStore
{
    /// <summary>The Secret's namespace and name don't depend on the kubeconfig, so this needs no connection.</summary>
    public string Description { get; } = target.Kubernetes.CreateSecretStore(config, logger).Description;

    public async Task<IReadOnlyDictionary<string, SensitiveValue>> LoadAsync(CancellationToken ct = default)
        => await (await StoreAsync(ct)).LoadAsync(ct);

    public async Task SaveAsync(
        IReadOnlyDictionary<string, SensitiveValue> all, IReadOnlyCollection<string> changed, CancellationToken ct = default)
        => await (await StoreAsync(ct)).SaveAsync(all, changed, ct);

    public async Task<IReadOnlyDictionary<string, SensitiveValue>> LoadCarriedOverAsync(CancellationToken ct = default)
        => await (await StoreAsync(ct)).LoadCarriedOverAsync(ct);

    /// <summary>The target caches the connection, so asking again per call is cheap.</summary>
    private async Task<ISecretStore> StoreAsync(CancellationToken ct)
        => target.Kubernetes.CreateSecretStore(await target.ConnectAsync(config, ct), logger);
}
