using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The container registry in <c>aca.acrLoginServer</c>: publish creates it when it doesn't exist, before the first image
/// is pushed, so a first deploy needs nothing set up by hand. A registry Deployify didn't create is used as it is.
/// </summary>
public sealed partial class AcaDeploymentTarget
{
    public async Task PublishAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        string appHostDirectory,
        CancellationToken ct = default)
    {
        if (manifest.Resources.Values.Any(r => r.IsBuiltImage))
        {
            await EnsureRegistryAsync(config, ct);
        }

        await publisher.PublishAsync(manifest, config, appHostDirectory, ct);
    }

    private async Task EnsureRegistryAsync(EnvironmentConfig config, CancellationToken ct)
    {
        var cfg = GetConfig(config);
        if (string.IsNullOrWhiteSpace(config.ContainerRegistry))
        {
            var server = string.IsNullOrWhiteSpace(cfg.AcrLoginServer) ? "<name>.azurecr.io" : cfg.AcrLoginServer;
            throw new InvalidOperationException(
                $"Container Apps pulls the images Deployify builds from a registry, and this environment has none. Set containerRegistry to \"{server}\"" +
                (server == cfg.AcrLoginServer ? "." : " and aca.acrLoginServer to the same; Deployify creates that registry when it doesn't exist."));
        }

        // Images that go elsewhere, such as to ghcr.io, don't need it.
        if (!string.Equals(config.ContainerRegistry.Split('/')[0], cfg.AcrLoginServer, StringComparison.OrdinalIgnoreCase) ||
            AzureRegistry().Match(cfg.AcrLoginServer!) is not { Success: true } match)
        {
            return;
        }

        var client = Client(cfg);
        var name = match.Groups["name"].Value.ToLowerInvariant();
        var managed = await client.IsRegistryManagedAsync(name, ct);
        if (managed is null)
        {
            // Not found may also mean no right to look: an identity that can only push to it. Only a name that nobody has
            // is a registry to create.
            if (!await client.IsNameFreeAsync("acr", name, ct))
            {
                logger.LogDebug("Registry {Registry} exists, or Azure didn't say; using it as it is.", cfg.AcrLoginServer);
                return;
            }

            await client.EnsureGroupAsync(cfg.ResourceGroup, ct);
            logger.LogInformation("Creating container registry {Registry} in {Group}.", cfg.AcrLoginServer, cfg.ResourceGroup);
            await client.CreateRegistryAsync(name, ct);
            managed = true;
        }

        // Only to a registry of Deployify's: Docker may be signed in to another one in a way that this would undo.
        if (managed == true && await client.LoginToRegistryAsync(name, config.ContainerRuntime == ContainerRuntime.Podman, ct) is { } error)
        {
            logger.LogWarning("Could not sign Docker in to {Registry}, so pushing the images may fail: {Message}", cfg.AcrLoginServer, error);
        }
    }

    /// <summary>A registry name as Azure takes it. One with a '-' has a suffix that Azure made up, so it exists already.</summary>
    [GeneratedRegex(@"^(?<name>[a-z0-9]{5,50})\.azurecr\.[a-z.]+$", RegexOptions.IgnoreCase)]
    private static partial Regex AzureRegistry();
}
