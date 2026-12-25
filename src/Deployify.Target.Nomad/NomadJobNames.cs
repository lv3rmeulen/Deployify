using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Deployify.Core.State;

namespace Deployify.Target.Nomad;

/// <summary>
/// What an environment's jobs are called in Nomad: the service's name, or <c>{prefix}-{service}</c> with
/// the <c>jobPrefix</c> setting. Several environments can then share a Nomad namespace (and Consul's
/// catalog, which Nomad namespaces don't divide) without deploying over each other. Everything named
/// after a job follows: its service registrations, Nomad Variables and host volumes.
/// </summary>
/// <remarks>
/// A prefixed job carries its prefix in <see cref="PrefixMetaKey"/>, and a job is an environment's own
/// only when that is exactly the environment's prefix (none for an environment without one). The name
/// alone doesn't say: <c>pr-42-api</c> could also be the service <c>pr-42-api</c> without a prefix.
/// </remarks>
public sealed class NomadJobNames
{
    /// <summary>Meta key that holds the prefix of a prefixed job. A job without a prefix doesn't have it.</summary>
    public const string PrefixMetaKey = "deployify-job-prefix";

    /// <summary>The longest service name Nomad and Consul take.</summary>
    private const int MaxLength = 63;

    /// <summary>Jobs named after their service, without a prefix.</summary>
    public static readonly NomadJobNames Unprefixed = new(null);

    /// <summary>Throws a readable error for a prefix that can't start a service name.</summary>
    public NomadJobNames(string? prefix)
    {
        Prefix = string.IsNullOrWhiteSpace(prefix) ? null : prefix.Trim();
        if (Prefix is not null && EnvironmentScopedSettings.NamespaceLabel(Prefix) != Prefix)
        {
            throw new FormatException(
                $"jobPrefix '{Prefix}' can't start a job name: use lowercase letters, digits and single '-', " +
                $"such as '{EnvironmentScopedSettings.NamespaceLabel(Prefix)}'.");
        }
    }

    /// <summary>The prefix, without the '-' after it; null for none.</summary>
    public string? Prefix { get; }

    /// <summary>The ID of <paramref name="service"/>'s job, which its Nomad or Consul service is registered as too.</summary>
    public string JobId(string service)
    {
        if (Prefix is null)
        {
            return service;
        }

        var id = $"{Prefix}-{service}";
        return id.Length <= MaxLength
            ? id
            : throw new InvalidOperationException(
                $"'{id}' ({id.Length} characters) is too long for a service name, which can have {MaxLength}. " +
                $"Set a shorter jobPrefix than '{Prefix}'.");
    }

    /// <summary>The host volume that holds the AppHost's volume <paramref name="name"/>.</summary>
    public string Volume(string name) => Prefix is null ? name : $"{Prefix}-{name}";

    /// <summary>The service whose job is <paramref name="jobId"/>, one of this environment's own.</summary>
    public string Service(string jobId)
        => Prefix is not null && jobId.StartsWith(Prefix + "-", StringComparison.Ordinal) ? jobId[(Prefix.Length + 1)..] : jobId;

    /// <summary>The meta that marks a job as Deployify's and, with a prefix, as this environment's.</summary>
    public Dictionary<string, string> Meta()
    {
        var meta = new Dictionary<string, string>(StringComparer.Ordinal) { [NomadClient.ManagedMetaKey] = "true" };
        if (Prefix is not null)
        {
            meta[PrefixMetaKey] = Prefix;
        }

        return meta;
    }

    /// <summary>True for the meta of a job with exactly this prefix. Doesn't say whether Deployify created the job.</summary>
    public bool HasPrefix(IReadOnlyDictionary<string, string>? meta) => meta?.GetValueOrDefault(PrefixMetaKey) == Prefix;

    /// <summary>
    /// Why a job with <paramref name="meta"/> that already has the ID <paramref name="jobId"/> isn't this
    /// environment's to replace, or null when it is: a service job or a run-once job Deployify created, with this prefix.
    /// </summary>
    public string? ForeignReason(string jobId, IReadOnlyDictionary<string, string>? meta)
    {
        if (meta is null || (!meta.ContainsKey(NomadClient.ManagedMetaKey) && !meta.ContainsKey(NomadJobRuns.JobMetaKey)))
        {
            var prefixMeta = Prefix is null ? "" : $", {PrefixMetaKey} = \"{Prefix}\"";
            return $"Nomad already has a job named '{jobId}' that Deployify didn't create (its meta has no {NomadClient.ManagedMetaKey}), " +
                   "so Deployify won't replace it. Rename the service, stop and purge that job, or let Deployify take it over by " +
                   $"adding meta {{ {NomadClient.ManagedMetaKey} = \"true\"{prefixMeta} }} to it.";
        }

        return HasPrefix(meta)
            ? null
            : $"Nomad already has a job named '{jobId}' that belongs to another Deployify environment (" +
              (meta.GetValueOrDefault(PrefixMetaKey) is { } other ? $"its {PrefixMetaKey} is '{other}'" : $"it has no {PrefixMetaKey}") +
              "), so Deployify won't replace it. Set another jobPrefix, or rename the service.";
    }

    /// <summary>The string values of a job's <c>Meta</c>, or null when it has none.</summary>
    internal static Dictionary<string, string>? ReadMeta(JsonElement job)
        => job.TryGetProperty("Meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            ? meta.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)
                .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal)
            : null;
}
