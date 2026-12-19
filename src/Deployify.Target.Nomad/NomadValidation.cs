using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;

namespace Deployify.Target.Nomad;

/// <summary>Validation of job files with Nomad's job validation API, for the Nomad and Nomad + Consul targets.</summary>
public static class NomadValidation
{
    /// <summary>
    /// Validates each job file. When Nomad can't be reached, nothing could be checked: every job gets
    /// that as its error, so <c>validate</c> and <c>ci</c> fail instead of calling the jobs valid. After
    /// the first such failure the rest get the same error without waiting for Nomad again.
    /// </summary>
    public static async Task<IReadOnlyList<ValidationResult>> ValidateAsync(
        NomadClient client, string address, IEnumerable<string> jobPaths, CancellationToken ct)
    {
        var results = new List<ValidationResult>();
        string? unreachable = null;
        foreach (var jobPath in jobPaths)
        {
            if (unreachable is not null)
            {
                results.Add(new ValidationResult { ArtifactName = jobPath, Errors = [unreachable] });
                continue;
            }

            try
            {
                results.Add(new ValidationResult { ArtifactName = jobPath, Errors = await client.ValidateJobAsync(jobPath, ct) });
            }
            catch (HttpRequestException ex) when (ex.StatusCode is not null)
            {
                // Nomad answered, and turned this job down: its error, and the others are still checked.
                results.Add(new ValidationResult { ArtifactName = jobPath, Errors = [ex.Message] });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                unreachable = $"could not validate with Nomad at {address}: {ex.Message}";
                results.Add(new ValidationResult { ArtifactName = jobPath, Errors = [unreachable] });
            }
        }

        return results;
    }
}
