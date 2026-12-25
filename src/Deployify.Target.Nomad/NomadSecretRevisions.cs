using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Nomad;

/// <summary>
/// A job's secrets, kept in its Nomad Variable as numbered revisions, so a new set of secrets
/// never reaches allocations that are already running.
/// </summary>
/// <remarks>
/// <para>
/// Each item of <c>nomad/jobs/{job}</c> is named <c>r{n}__{KEY}</c>. A job's template reads one
/// revision; the job file names it with <see cref="Placeholder"/>, which is filled in when the job
/// is planned or submitted. When the secrets change, apply adds a new revision next to the old
/// ones instead of overwriting them, so the running allocations render exactly what they rendered
/// before and don't restart. The new job version names the new revision, so Nomad rolls it out
/// like any other change (rolling update or canaries), plan reports the job as changed, and when
/// Nomad reverts a failed deployment (<c>auto_revert</c>) the old version finds its old secrets.
/// </para>
/// <para>
/// Items written before revisions existed (plain <c>{KEY}</c>) count as revision 0. The newest
/// <see cref="Kept"/> revisions are kept, plus any the running job version still reads.
/// </para>
/// </remarks>
public static partial class NomadSecretRevisions
{
    /// <summary>Stands in for the revision (<c>r3</c>) in a job file's template until the job is planned or submitted.</summary>
    public const string Placeholder = "@@deployify-secrets-rev@@";

    /// <summary>Revisions kept in a job's variable, besides any the running job version still reads.</summary>
    public const int Kept = 5;

    /// <summary>The name of a revision: <c>r3</c>.</summary>
    public static string Name(int revision) => "r" + revision.ToString(CultureInfo.InvariantCulture);

    /// <summary>The item that holds <paramref name="key"/> in <paramref name="revision"/>: <c>r3__DB_PASSWORD</c>.</summary>
    public static string ItemKey(string revision, string key) => $"{revision}__{key}";

    /// <summary>The item a job file's template reads, with the revision still a placeholder.</summary>
    public static string TemplateKey(string key) => ItemKey(Placeholder, key);

    /// <summary>
    /// Makes sure the job's variable holds <paramref name="secrets"/> as a revision and returns its
    /// name. An identical revision is reused; otherwise a new one is added and old ones beyond
    /// <see cref="Kept"/> are dropped, never one the job's current version reads.
    /// </summary>
    public static async Task<string> StageAsync(
        NomadClient client, string job, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
    {
        var path = NomadVariables.JobPath(job);
        var current = await client.GetVariableItemsAsync(path, ct);
        var inUse = ReferencedBy(await client.GetJobJsonAsync(job, ct));
        var (revision, items) = Stage(current, secrets, inUse);
        if (items is not null)
        {
            await client.PutVariableAsync(path, items, ct);
        }

        return revision;
    }

    /// <summary>The revision <see cref="StageAsync"/> would use, without writing anything (for plan).</summary>
    public static async Task<string> PeekAsync(
        NomadClient client, string job, IReadOnlyDictionary<string, string> secrets, CancellationToken ct)
        => Stage(await client.GetVariableItemsAsync(NomadVariables.JobPath(job), ct), secrets, new HashSet<int>()).Revision;

    /// <summary>
    /// The revision for <paramref name="secrets"/> and the variable's new items, or null items when
    /// <paramref name="current"/> already holds them unchanged.
    /// </summary>
    public static (string Revision, Dictionary<string, string>? Items) Stage(
        IReadOnlyDictionary<string, string>? current, IReadOnlyDictionary<string, string> secrets, IReadOnlySet<int> inUse)
    {
        var revisions = Parse(current);
        var same = revisions.Where(r => r.Key > 0 && SameItems(r.Value, secrets)).Select(r => r.Key).DefaultIfEmpty(-1).Max();
        if (same > 0)
        {
            return (Name(same), null);
        }

        var next = revisions.Keys.DefaultIfEmpty(0).Max() + 1;
        var keep = revisions.Keys
            .OrderByDescending(r => r)
            .Take(Kept - 1)
            .Concat(revisions.Keys.Where(inUse.Contains))
            .ToHashSet();

        var items = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var revision in keep)
        {
            foreach (var (key, value) in revisions[revision])
            {
                items[revision == 0 ? key : ItemKey(Name(revision), key)] = value;
            }
        }

        foreach (var (key, value) in secrets)
        {
            items[ItemKey(Name(next), key)] = value;
        }

        return (Name(next), items);
    }

    /// <summary>The variable's items by revision; items without a revision are revision 0.</summary>
    public static SortedDictionary<int, Dictionary<string, string>> Parse(IReadOnlyDictionary<string, string>? items)
    {
        var revisions = new SortedDictionary<int, Dictionary<string, string>>();
        foreach (var (item, value) in items ?? new Dictionary<string, string>())
        {
            var m = ItemRegex().Match(item);
            var (revision, key) = m.Success
                ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value)
                : (0, item);
            if (!revisions.TryGetValue(revision, out var set))
            {
                revisions[revision] = set = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            set[key] = value;
        }

        return revisions;
    }

    /// <summary>
    /// The revisions the templates of a job (GET /v1/job/:id JSON) read; 0 when a template reads
    /// the job's variable without one (written before revisions existed).
    /// </summary>
    public static IReadOnlySet<int> ReferencedBy(string? jobJson)
    {
        var used = new HashSet<int>();
        if (jobJson is null)
        {
            return used;
        }

        using var doc = JsonDocument.Parse(jobJson);
        foreach (var template in Templates(doc.RootElement))
        {
            var refs = ReferenceRegex().Matches(template).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList();
            if (refs.Count > 0)
            {
                used.UnionWith(refs);
            }
            else if (OwnVariableRegex().IsMatch(template))
            {
                used.Add(0);
            }
        }

        return used;
    }

    private static IEnumerable<string> Templates(JsonElement job)
    {
        if (!job.TryGetProperty("TaskGroups", out var groups) || groups.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("Tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var task in tasks.EnumerateArray())
            {
                if (!task.TryGetProperty("Templates", out var templates) || templates.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var t in templates.EnumerateArray())
                {
                    if (t.TryGetProperty("EmbeddedTmpl", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        yield return text.GetString()!;
                    }
                }
            }
        }
    }

    private static bool SameItems(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>Reads the variable at the job's own path, which holds its secrets; ServiceDiscovery waits on a longer one.</summary>
    [GeneratedRegex("nomadVar \"nomad/jobs/[^/\"]+\"")]
    private static partial Regex OwnVariableRegex();

    [GeneratedRegex(@"^r([0-9]{1,9})__(.+)$", RegexOptions.Singleline)]
    private static partial Regex ItemRegex();

    [GeneratedRegex(@"index \. ""r([0-9]{1,9})__")]
    private static partial Regex ReferenceRegex();
}
