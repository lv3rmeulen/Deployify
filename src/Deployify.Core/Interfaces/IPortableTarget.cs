using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Jobs;
using Deployify.Core.Models;

namespace Deployify.Core.Interfaces;

/// <summary>
/// Optional capability of an <see cref="IDeploymentTarget"/>: write artifacts that run without Deployify, for
/// <c>deployify generate --portable</c>. They leave out the values of secrets, for whoever runs them to fill in.
/// </summary>
public interface IPortableTarget
{
    /// <summary>
    /// Writes the artifacts to <paramref name="outputDirectory"/> and returns their paths. The environment's parameter source
    /// has no values for secrets (<see cref="Expressions.WithheldSecretsParameterSource"/>).
    /// </summary>
    /// <param name="manifest">The manifest, with references and jobs applied.</param>
    /// <param name="jobs">The manifest's jobs, which apply would run itself.</param>
    /// <param name="config">The environment.</param>
    /// <param name="outputDirectory">A folder of their own, next to the environment's output folder.</param>
    /// <param name="ct">Cancels the run.</param>
    Task<IReadOnlyList<string>> GeneratePortableAsync(
        AspireManifest manifest, JobPlan jobs, EnvironmentConfig config, string outputDirectory, CancellationToken ct = default);
}
