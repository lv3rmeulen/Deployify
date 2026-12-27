using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.ResourceSources;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.OpenShift;

/// <summary>
/// The Kubernetes Secret store, connected to the cluster when it's first used rather than when it's
/// made. <see cref="ISecretStoreProvider.CreateSecretStore"/> is synchronous; connecting (writing the
/// token's kubeconfig, checking for Routes) isn't, and waiting on it there would block a thread.
/// </summary>
internal sealed class OpenShiftSecretStore(OpenShiftDeploymentTarget target, EnvironmentConfig config, ILogger logger)
    : ISecretStore
{
    /// <summary>The Secret's namespace and name don't depend on the login, so this needs no connection.</summary>
    public string Description { get; } =
        target.Kubernetes.CreateSecretStore(OpenShiftDeploymentTarget.Prepare(config), logger).Description;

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

/// <summary>
/// The Kubernetes resource source, connected to the cluster when it's first watched rather than when
/// it's made (<see cref="IResourceSourceProvider.CreateResourceSource"/> is synchronous). Until the
/// cluster can be used (no token yet, the API server down), <see cref="WatchAsync"/> tries again at
/// every poll: <c>deployify dashboard</c> serves anyway, and the resources appear once it can.
/// </summary>
internal sealed class OpenShiftResourceSource(
    OpenShiftDeploymentTarget target, EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    : IResourceSource
{
    private readonly ILogger _logger = loggers.CreateLogger<OpenShiftResourceSource>();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IResourceSource? _inner;

    public string DisplayName { get; } = Describe(config);

    private static string Describe(EnvironmentConfig config)
    {
        var kubernetes = KubernetesDeploymentTarget.GetConfig(OpenShiftDeploymentTarget.Prepare(config));
        var cluster = OpenShiftDeploymentTarget.LoginServer(OpenShiftDeploymentTarget.GetOpenShiftConfig(config), kubernetes).Server
                      ?? kubernetes.Context
                      ?? "current context";
        return $"OpenShift ({cluster}, {(kubernetes.SharedNamespace ? $"namespace {kubernetes.Namespace!.Trim()}" : $"{kubernetes.NamespacePrefix}-*")})";
    }

    public async IAsyncEnumerable<IReadOnlyList<ResourceSnapshot>> WatchAsync([EnumeratorCancellation] CancellationToken ct)
    {
        IResourceSource? inner = null;
        string? lastError = null;
        while (inner is null)
        {
            try
            {
                inner = await SourceAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Once per distinct reason: a dashboard left running shouldn't repeat it every poll.
                if (ex.Message != lastError)
                {
                    _logger.LogWarning("Can't watch {Name} yet, trying again every {Seconds} s: {Message}",
                        DisplayName, options.PollInterval.TotalSeconds, ex.Message);
                    lastError = ex.Message;
                }

                await Task.Delay(options.PollInterval, ct);
            }
        }

        if (lastError is not null)
        {
            _logger.LogInformation("Watching {Name} now.", DisplayName);
        }

        await foreach (var set in inner.WatchAsync(ct))
        {
            yield return set;
        }
    }

    public async IAsyncEnumerable<ResourceLogLine> WatchLogsAsync(
        string resourceName, bool follow, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var line in (await SourceAsync(ct)).WatchLogsAsync(resourceName, follow, ct))
        {
            yield return line;
        }
    }

    public async Task<ResourceCommandResult> ExecuteCommandAsync(string resourceName, string commandName, CancellationToken ct)
    {
        IResourceSource inner;
        try
        {
            inner = await SourceAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ResourceCommandResult.Failed(ex.Message);
        }

        return await inner.ExecuteCommandAsync(resourceName, commandName, ct);
    }

    public void RequestRefresh() => _inner?.RequestRefresh();

    public async ValueTask DisposeAsync()
    {
        if (_inner is not null)
        {
            await _inner.DisposeAsync();
        }

        _lock.Dispose();
    }

    /// <summary>The Kubernetes source over the connected environment, made once.</summary>
    private async Task<IResourceSource> SourceAsync(CancellationToken ct)
    {
        if (_inner is { } made)
        {
            return made;
        }

        await _lock.WaitAsync(ct);
        try
        {
            return _inner ??= target.Kubernetes.CreateResourceSource(await target.ConnectAsync(config, ct), options, loggers);
        }
        finally
        {
            _lock.Release();
        }
    }
}
