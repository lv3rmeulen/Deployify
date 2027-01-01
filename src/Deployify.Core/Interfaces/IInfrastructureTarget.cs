using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;

namespace Deployify.Core.Interfaces;

/// <summary>
/// Optional capability of an <see cref="IDeploymentTarget"/>: create the cloud resources the AppHost describes (a
/// database, a storage account) before the services that use them.
/// </summary>
public interface IInfrastructureTarget
{
    /// <summary>
    /// Creates or updates the resources, and writes the services' artifacts again now that what they need to know of
    /// them (addresses, identities) is known. Runs on every apply, before the jobs and services; does nothing for a
    /// manifest without such resources. Throws when one can't be created: no service has changed then.
    /// </summary>
    Task ProvisionAsync(InfrastructureRequest request, CancellationToken ct = default);
}

/// <summary>What <see cref="IInfrastructureTarget.ProvisionAsync"/> gets.</summary>
public sealed class InfrastructureRequest
{
    public required AspireManifest Manifest { get; init; }

    public required EnvironmentConfig Config { get; init; }

    /// <summary>Where the services' artifacts are.</summary>
    public required string OutputDirectory { get; init; }

    /// <summary>Receives progress: the resource, and what happened to it.</summary>
    public Action<string, string>? OnProgress { get; init; }
}
