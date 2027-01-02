using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// A service's SSM secrets, kept as numbered revisions, so a task definition revision always reads the values it was
/// registered with.
/// </summary>
/// <remarks>
/// <para>
/// ECS can't pin an SSM parameter to a version in a task definition: a task reads the parameter's newest value when
/// it starts. Overwriting a parameter therefore changed the secrets of older task definition revisions too, so tasks
/// the circuit breaker brought back (or replaced later) ran old code with new secrets.
/// </para>
/// <para>
/// Each set of values gets a path of its own instead: <c>{secretsPrefix}/{service}/r{n}/{VAR}</c>. The task definition
/// file names the revision with <see cref="Placeholder"/>, which apply fills in when it registers the revision. An
/// identical set of values reuses its revision, so an unchanged service registers an identical task definition.
/// Parameters written before revisions existed (<c>{secretsPrefix}/{service}/{VAR}</c>) count as revision 0 and are
/// never written again. The newest <see cref="Kept"/> revisions are kept, plus any that the service's current
/// deployments read.
/// </para>
/// </remarks>
public static partial class EcsSecretRevisions
{
    /// <summary>Stands in for the revision (<c>r3</c>) in a task definition file until apply registers it.</summary>
    public const string Placeholder = "@@deployify-secrets-rev@@";

    /// <summary>Revisions kept for a service, besides any its current deployments read.</summary>
    public const int Kept = 5;

    /// <summary>The path under which a service's secret parameters are kept.</summary>
    public static string ServicePath(EcsTargetConfig cfg, string service) => $"{EcsTaskDefinitionGenerator.SecretsPrefix(cfg)}/{service}";

    /// <summary>The parameter holding <paramref name="key"/> in <paramref name="revision"/> (0: the path of earlier versions).</summary>
    public static string ParameterName(EcsTargetConfig cfg, string service, int revision, string key)
        => revision == 0
            ? $"{ServicePath(cfg, service)}/{key}"
            : $"{ServicePath(cfg, service)}/r{revision.ToString(CultureInfo.InvariantCulture)}/{key}";

    /// <summary>The <c>valueFrom</c> a task definition file gets, with the revision still a placeholder.</summary>
    public static string TemplateName(EcsTargetConfig cfg, string service, string key) => $"{ServicePath(cfg, service)}/{Placeholder}/{key}";

    /// <summary>A task definition with its placeholder replaced by <paramref name="revision"/>.</summary>
    public static string Fill(string taskDefinitionJson, int revision)
        => revision == 0
            ? taskDefinitionJson.Replace($"/{Placeholder}/", "/", StringComparison.Ordinal)
            : taskDefinitionJson.Replace(Placeholder, "r" + revision.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>The revision a <c>valueFrom</c> of the service reads, or null when it isn't one of its parameters.</summary>
    public static int? RevisionOf(EcsTargetConfig cfg, string service, string valueFrom)
    {
        var path = ServicePath(cfg, service) + "/";
        var at = valueFrom.IndexOf(path, StringComparison.Ordinal); // a name, or an ARN that ends in one
        if (at < 0 || (at > 0 && !valueFrom[..at].EndsWith(":parameter", StringComparison.Ordinal)))
        {
            return null;
        }

        return Parse(valueFrom[(at + path.Length)..]) is { } parsed ? parsed.Revision : null;
    }

    /// <summary>The service's parameters by revision, then by key.</summary>
    internal static Dictionary<int, Dictionary<string, SsmParameter>> ByRevision(
        IReadOnlyDictionary<string, SsmParameter> parameters, string servicePath)
    {
        var result = new Dictionary<int, Dictionary<string, SsmParameter>>();
        foreach (var (name, parameter) in parameters)
        {
            if (!name.StartsWith(servicePath + "/", StringComparison.Ordinal) ||
                Parse(name[(servicePath.Length + 1)..]) is not { } parsed)
            {
                continue;
            }

            if (!result.TryGetValue(parsed.Revision, out var keys))
            {
                result[parsed.Revision] = keys = new Dictionary<string, SsmParameter>(StringComparer.Ordinal);
            }

            keys[parsed.Key] = parameter;
        }

        return result;
    }

    /// <summary><c>KEY</c> → (0, KEY); <c>r3/KEY</c> → (3, KEY); anything else → null.</summary>
    private static (int Revision, string Key)? Parse(string relative)
    {
        var slash = relative.IndexOf('/');
        if (slash < 0)
        {
            return relative.Length > 0 ? (0, relative) : null;
        }

        var match = RevisionSegment().Match(relative[..slash]);
        var key = relative[(slash + 1)..];
        return match.Success && key.Length > 0 && !key.Contains('/')
            ? (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), key)
            : null;
    }

    [GeneratedRegex("^r([1-9][0-9]{0,8})$")]
    private static partial Regex RevisionSegment();

    /// <summary>
    /// Makes sure a revision holds exactly <paramref name="secrets"/> and returns it with each parameter's version. An
    /// identical revision is reused; otherwise a new one is written, and old ones beyond <see cref="Kept"/> are deleted,
    /// never one in <paramref name="inUse"/>. With <paramref name="inUse"/> null (the current deployments couldn't be
    /// read), nothing is deleted.
    /// </summary>
    public static async Task<(int Revision, IReadOnlyDictionary<string, long> Versions)> StageAsync(
        ISsmParameterClient client, EcsTargetConfig cfg, string service, IReadOnlyDictionary<string, string> secrets,
        IReadOnlySet<int>? inUse, CancellationToken ct)
    {
        var path = ServicePath(cfg, service);
        var revisions = ByRevision(await client.GetParametersByPathAsync(path, ct), path);

        var same = revisions
            .Where(r => r.Value.Count == secrets.Count &&
                        secrets.All(s => r.Value.TryGetValue(s.Key, out var p) && p.Value.Reveal() == s.Value))
            .Select(r => (int?)r.Key)
            .Max();
        if (same is { } existing)
        {
            return (existing, revisions[existing].ToDictionary(p => p.Key, p => p.Value.Version, StringComparer.Ordinal));
        }

        var next = revisions.Count == 0 ? 1 : Math.Max(1, revisions.Keys.Max() + 1);
        var versions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in secrets)
        {
            versions[key] = await client.PutSecureStringParameterAsync(ParameterName(cfg, service, next, key), value, ct);
        }

        if (inUse is not null)
        {
            var keep = revisions.Keys.Append(next).OrderByDescending(r => r).Take(Kept).Concat(inUse).ToHashSet();
            var stale = revisions.Where(r => !keep.Contains(r.Key)).SelectMany(r => r.Value.Keys.Select(k => ParameterName(cfg, service, r.Key, k))).ToList();
            if (stale.Count > 0)
            {
                await client.DeleteParametersAsync(stale, ct);
            }
        }

        return (next, versions);
    }
}
