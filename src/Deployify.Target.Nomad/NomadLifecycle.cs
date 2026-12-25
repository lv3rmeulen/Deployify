using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// Destroy and prune for Nomad, shared by the Nomad and Nomad + Consul targets. Ownership is
/// the job meta every generated job carries (<see cref="NomadJobNames.Meta"/>); deleting
/// a service purges its job and, unless secrets are kept, its Nomad Variable and the rollback
/// copies of it. Its host volumes hold data, so they are deleted only with <c>--volumes</c>.
/// </summary>
public static class NomadLifecycle
{
    /// <summary>The services whose jobs are this environment's.</summary>
    public static async Task<IReadOnlyList<ManagedService>> ListManagedAsync(NomadClient client, CancellationToken ct)
        => [.. (await client.GetManagedJobNamesAsync(ct)).Select(n => new ManagedService(client.Names.Service(n)))];

    /// <summary>Deletes the job with the ID <paramref name="job"/> and what belongs to it.</summary>
    public static async Task DeleteServiceAsync(
        NomadClient client, string job, DeleteOptions options, ILogger logger, CancellationToken ct,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        // The volumes it mounts are read from the job before it goes; with --volumes they go too.
        var volumes = new List<string>();
        if (await client.GetJobJsonAsync(job, ct) is { } jobJson)
        {
            if (options.RemoveVolumes)
            {
                volumes.AddRange(NomadVolumes.Sources(jobJson));
            }

            await client.StopJobAsync(job, purge: true, ct);
            logger.LogInformation("Purged Nomad job {Job}.", job);
        }

        await NomadVolumes.DeleteAsync(client, volumes, logger, ct, delay);

        if (options.KeepSecrets)
        {
            return;
        }

        var paths = new List<string>();
        if (await client.GetVariableItemsAsync(NomadVariables.JobPath(job), ct) is not null)
        {
            paths.Add(NomadVariables.JobPath(job));
        }

        // The registry password (registryAuth Secret) is kept under the job's own path.
        paths.AddRange(await client.ListVariablePathsAsync($"{NomadVariables.JobPath(job)}/", ct));
        paths.AddRange(await client.ListVariablePathsAsync($"{NomadRollout.BackupRoot}/{job}/", ct));
        foreach (var path in paths)
        {
            await client.DeleteVariableAsync(path, ct);
            logger.LogInformation("Deleted Nomad variable {Path}.", path);
        }
    }

    public static IReadOnlyList<string> DescribeKept(string @namespace, DeleteOptions options)
    {
        var kept = new List<string> { $"the Nomad namespace '{@namespace}' and anything not created by Deployify" };
        if (!options.RemoveVolumes)
        {
            kept.Add("the services' Nomad host volumes, with their data (pass --volumes to delete them)");
        }

        if (options.KeepSecrets)
        {
            kept.Add("the services' Nomad Variables (--keep-secrets)");
        }

        return kept;
    }
}
