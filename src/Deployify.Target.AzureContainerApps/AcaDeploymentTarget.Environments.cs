using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>An AppHost with several Container Apps environments (<c>WithComputeEnvironment</c>), where Deployify has one.</summary>
public sealed partial class AcaDeploymentTarget
{
    /// <summary>
    /// Why the services can't all go to <c>aca.environmentName</c>, or null: the AppHost keeps them apart. Environments in
    /// <paramref name="ignore"/> don't count, which is how somebody says that one is fine.
    /// </summary>
    internal static string? EnvironmentsProblem(AspireManifest manifest, IReadOnlyCollection<string> ignore)
    {
        var environments = manifest.Resources
            .Where(r => ResourceTypes.IsRunnable(r.Value))
            .Select(r => (Service: r.Key, Environment: AcaAzureModules.EnvironmentOf(r.Value)))
            .Where(r => r.Environment is not null && !ignore.Contains(r.Environment))
            .GroupBy(r => r.Environment!, r => r.Service, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        return environments.Count <= 1
            ? null
            : "The AppHost spreads its services over several Container Apps environments: " +
              string.Join(", ", environments.Select(e => $"{e.Key} ({string.Join(", ", e.Order(StringComparer.Ordinal))})")) +
              ". Deployify deploys them all to the one in aca.environmentName, where they can reach each other. If that is fine, list all but one of the " +
              $"AppHost's environments in ignoreResources: {string.Join(", ", environments.Skip(1).Select(e => e.Key))}.";
    }

    /// <summary>Stops plan, generate and apply on <see cref="EnvironmentsProblem"/>.</summary>
    private static void CheckEnvironments(AspireManifest manifest, EnvironmentConfig config)
    {
        if (EnvironmentsProblem(manifest, config.IgnoreResources) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }
    }
}
