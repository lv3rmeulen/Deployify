using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

public sealed class NomadClient : IDisposable
{
    /// <summary>Job meta key Deployify sets on every job it generates.</summary>
    public const string ManagedMetaKey = "deployify-managed";

    private readonly HttpClient _http;
    private readonly ILogger<NomadClient> _logger;
    private readonly string? _registryPassword;
    private readonly string? _region;

    /// <param name="handler">TLS settings and the region (see <see cref="ApiConnection.Handler"/>); none for plain HTTP.</param>
    /// <param name="region">The region jobs are registered in, when they don't name one.</param>
    /// <param name="names">What the environment's jobs are called; without a prefix by default.</param>
    public NomadClient(string address, string? token, ILogger<NomadClient> logger,
        string @namespace = "default", string? registryPassword = null, HttpMessageHandler? handler = null, string? region = null,
        NomadJobNames? names = null)
    {
        Names = names ?? NomadJobNames.Unprefixed;
        _logger = logger;
        _registryPassword = registryPassword;
        _region = region;
        NamespaceName = string.IsNullOrWhiteSpace(@namespace) ? "default" : @namespace;
        Ns = NamespaceName;
        _http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: true) { BaseAddress = new Uri(address.TrimEnd('/') + "/") };
        if (!string.IsNullOrWhiteSpace(token))
        {
            _http.DefaultRequestHeaders.Add("X-Nomad-Token", token);
        }
    }

    /// <summary>What the environment's jobs are called, which also tells them from other environments' jobs.</summary>
    public NomadJobNames Names { get; }

    /// <summary>The namespace every call works in.</summary>
    private string NamespaceName { get; }

    private string Ns => $"namespace={Uri.EscapeDataString(field)}";

    /// <summary>
    /// Why Nomad can't be used, or null when it can. Lists the namespace's jobs, which every command needs,
    /// rather than reading the agent, which takes agent:read: a permission nothing else here uses.
    /// </summary>
    public async Task<string?> PingAsync(CancellationToken ct = default)
    {
        var address = _http.BaseAddress!.ToString().TrimEnd('/');
        try
        {
            var resp = await _http.GetAsync($"v1/jobs?{Ns}&per_page=1", ct);
            if (resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (resp.StatusCode is not (System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized))
            {
                return $"Nomad at {address} answered {(int)resp.StatusCode}: {body}";
            }

            return _http.DefaultRequestHeaders.Contains("X-Nomad-Token")
                ? $"Nomad at {address} turned the token down ({body}). It needs access to namespace '{NamespaceName}', list-jobs at least."
                : $"Nomad at {address} needs an ACL token ({body}). Set token, or NOMAD_TOKEN.";
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Nomad ping failed.");
            return $"Cannot reach Nomad at {address}. Is it running?";
        }
    }

    /// <summary>
    /// IDs of jobs in the configured namespace that are not dead, or only because their count is 0. When
    /// <paramref name="managedOnly"/> is true only jobs Deployify created for this environment
    /// (see <see cref="NomadJobNames"/>) are returned, so plan never proposes deleting another
    /// team's or another environment's jobs.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetRunningJobNamesAsync(
        bool managedOnly = false, CancellationToken ct = default)
    {
        var jobs = await _http.GetFromJsonAsync<List<NomadJobStub>>($"v1/jobs?{Ns}&meta=true", ct) ?? [];
        var names = new List<string>();
        foreach (var job in jobs.Where(j => !managedOnly || IsManaged(j)))
        {
            // Nomad calls a job dead when nothing of it runs, so also one that asks for no allocations.
            if (!string.Equals(job.Status, "dead", StringComparison.OrdinalIgnoreCase) ||
                (!job.Stop && IsManaged(job) && await GetJobAsync(job.Id, ct) is { IsBatch: false, Count: 0 }))
            {
                names.Add(job.Id);
            }
        }

        return names;
    }

    /// <summary>
    /// Every job in the namespace that Deployify created for this environment, stopped (dead) ones included,
    /// so destroy also purges jobs a rollback took out of service. Throws when Nomad can't be reached.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetManagedJobNamesAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/jobs?{Ns}&meta=true", ct);
        await EnsureSuccessAsync(resp, "list jobs", ct);
        var jobs = await resp.Content.ReadFromJsonAsync<List<NomadJobStub>>(ct) ?? [];
        return [.. jobs.Where(IsManaged).Select(j => j.Id)];
    }

    private bool IsManaged(NomadJobStub job) => job.Meta is not null && job.Meta.ContainsKey(ManagedMetaKey) && Names.HasPrefix(job.Meta);

    /// <summary>
    /// Asks Nomad what submitting the job file at <paramref name="jobPath"/> would change, using
    /// the job plan API. Returns Nomad's diff type: "None", "Added", "Edited" or "Deleted".
    /// <paramref name="secretsRevision"/> is the revision of the job's secrets the job would read
    /// (see <see cref="NomadSecretRevisions"/>); null for a job without secrets.
    /// </summary>
    public async Task<string> PlanJobAsync(string jobPath, string? secretsRevision, CancellationToken ct = default)
    {
        var (jobId, job) = await ReadJobAsync(jobPath, secretsRevision, ct);
        EnsureSecretsRevision(jobId, job);
        await EnsureRegistrySecretAsync(job, write: false, ct);
        await RequestVolumeAccessAsync(job, ct);
        using var doc = await PlanAsync(job, ct);
        return doc.RootElement.TryGetProperty("Diff", out var diff) &&
               diff.ValueKind == JsonValueKind.Object &&
               diff.TryGetProperty("Type", out var type)
            ? type.GetString() ?? "None"
            : "None";
    }

    /// <summary>Reads a job file, with the registry password and the secrets revision filled in.</summary>
    public Task<(string JobId, JsonObject Job)> ReadJobFileAsync(
        string jobPath, string? secretsRevision, CancellationToken ct = default)
        => ReadJobAsync(jobPath, secretsRevision, ct);

    /// <summary>Registers <paramref name="job"/> as it is (POST /v1/jobs) and returns the evaluation ID.</summary>
    public async Task<string> SubmitJobAsync(JsonObject job, CancellationToken ct = default)
    {
        EnsureSecretsRevision(job["ID"]?.GetValue<string>() ?? "", job);
        var id = job["ID"]?.GetValue<string>() ?? "";
        var existing = await GetJobJsonAsync(id, ct);
        if (existing is not null)
        {
            EnsureNotForeign(id, existing);
        }

        await EnsureRegistrySecretAsync(job, write: true, ct);
        if (!await RequestVolumeAccessAsync(job, ct))
        {
            await WarnAboutUnplaceableVolumesAsync(job, ct);
        }

        if (existing is not null)
        {
            await KeepScaledToZeroAsync(id, existing, job, ct);
        }

        var submitResp = await _http.PostAsync($"v1/jobs?{Ns}", JsonBody(new JsonObject { ["Job"] = InRegion(job) }), ct);
        await EnsureSuccessAsync(submitResp, "submit", ct);
        using var doc = JsonDocument.Parse(await submitResp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("EvalID", out var eval) ? eval.GetString() ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// Marks the current version of a job as stable (POST /v1/job/:id/stable) when its count is 0 and
    /// <paramref name="next"/>, about to replace it, has auto_revert. Nomad reverts to the last stable version, and
    /// only marks one itself after a successful deployment, which a version with a count of 0 never has:
    /// it would go back further, and start an old version of a service that was scaled to zero.
    /// </summary>
    private async Task KeepScaledToZeroAsync(string jobId, string existing, JsonObject next, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(existing);
        var current = JobInfo(doc.RootElement);
        var autoRevert = (next["TaskGroups"] as JsonArray ?? []).OfType<JsonObject>()
            .Any(g => (bool?)(g["Update"] as JsonObject)?["AutoRevert"] == true);
        if (!autoRevert || current is not { Count: 0, Stop: false, IsBatch: false } ||
            (doc.RootElement.TryGetProperty("Stable", out var stable) && stable.ValueKind == JsonValueKind.True))
        {
            return;
        }

        try
        {
            var resp = await _http.PostAsJsonAsync($"v1/job/{Uri.EscapeDataString(jobId)}/stable?{Ns}",
                new { JobID = jobId, JobVersion = current.Version, Stable = true }, ct);
            await EnsureSuccessAsync(resp, $"mark {jobId} version {current.Version} as stable", ct);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Could not mark version {Version} of {Job}, with a count of 0, as stable ({Message}). If this " +
                               "deploy fails, Nomad may start an older version.", current.Version, jobId, ex.Message);
        }
    }

    /// <summary>
    /// Registers the job file at <paramref name="jobPath"/>, reading revision
    /// <paramref name="secretsRevision"/> of its secrets (null for a job without secrets).
    /// </summary>
    public async Task<string> SubmitJobAsync(string jobPath, string? secretsRevision, CancellationToken ct = default)
    {
        var (_, job) = await ReadJobAsync(jobPath, secretsRevision, ct);
        return await SubmitJobAsync(job, ct);
    }

    /// <summary>
    /// A job whose template still names no secrets revision would render empty secrets, so it is
    /// never sent to Nomad: its secrets must be staged first (see <see cref="NomadSecretRevisions"/>).
    /// </summary>
    private static void EnsureSecretsRevision(string jobId, JsonObject job)
    {
        if (job.ToJsonString().Contains(NomadSecretRevisions.Placeholder, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Job '{jobId}' reads secrets, but no revision of them was given; stage the secrets before sending the job.");
        }
    }

    /// <summary>
    /// Creates or replaces the Nomad Variable at <paramref name="path"/> with <paramref name="items"/>
    /// (PUT /v1/var/:path) in the configured namespace.
    /// </summary>
    public async Task PutVariableAsync(string path, IReadOnlyDictionary<string, string> items, CancellationToken ct = default)
    {
        var resp = await _http.PutAsJsonAsync($"v1/var/{EscapePath(path)}?{Ns}", new { Path = path, Items = items }, ct);
        await EnsureSuccessAsync(resp, $"write variable {path}", ct);
    }

    public async Task StopJobAsync(string jobName, bool purge = false, CancellationToken ct = default)
    {
        var resp = await _http.DeleteAsync(
            $"v1/job/{Uri.EscapeDataString(jobName)}?{Ns}&purge={purge.ToString().ToLowerInvariant()}", ct);
        await EnsureSuccessAsync(resp, "stop", ct);
    }

    public async Task<IReadOnlyList<string>> ValidateJobAsync(string jobPath, CancellationToken ct = default)
    {
        var (_, job) = await ReadJobAsync(jobPath, ct);
        var valResp = await _http.PostAsync("v1/validate/job", JsonBody(new JsonObject { ["Job"] = InRegion(job) }), ct);
        await EnsureSuccessAsync(valResp, "validate", ct);
        using var doc = JsonDocument.Parse(await valResp.Content.ReadAsStringAsync(ct));
        var errors = new List<string>();
        if (doc.RootElement.TryGetProperty("ValidationErrors", out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in el.EnumerateArray())
            {
                errors.Add(e.GetString() ?? "");
            }
        }

        return errors;
    }

    // ── Rollout ───────────────────────────────────────────────────────────────

    /// <summary>The job's current version and status, or null when Nomad doesn't know the job.</summary>
    public async Task<NomadJobInfo?> GetJobAsync(string jobId, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/job/{Uri.EscapeDataString(jobId)}?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, $"read job {jobId}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return JobInfo(doc.RootElement);
    }

    private static NomadJobInfo JobInfo(JsonElement root)
        => new(
            root.TryGetProperty("Version", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0,
            root.TryGetProperty("Status", out var st) ? st.GetString() ?? "" : "",
            root.TryGetProperty("Stop", out var stop) && stop.ValueKind == JsonValueKind.True,
            root.TryGetProperty("Type", out var type) ? type.GetString() : null)
        {
            Count = root.TryGetProperty("TaskGroups", out var groups) && groups.ValueKind == JsonValueKind.Array
                ? groups.EnumerateArray().Sum(g => g.TryGetProperty("Count", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 1)
                : null
        };

    /// <summary>All deployments of the job (GET /v1/job/:id/deployments), newest job version first.</summary>
    public async Task<IReadOnlyList<NomadDeploymentInfo>> GetDeploymentsAsync(string jobId, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/job/{Uri.EscapeDataString(jobId)}/deployments?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return [];
        }

        await EnsureSuccessAsync(resp, $"read deployments of {jobId}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<NomadDeploymentInfo>();
        foreach (var d in doc.RootElement.EnumerateArray())
        {
            int desired = 0, healthy = 0, unhealthy = 0, canaries = 0;
            var promoted = true;
            if (d.TryGetProperty("TaskGroups", out var groups) && groups.ValueKind == JsonValueKind.Object)
            {
                foreach (var g in groups.EnumerateObject())
                {
                    desired += Int(g.Value, "DesiredTotal");
                    healthy += Int(g.Value, "HealthyAllocs");
                    unhealthy += Int(g.Value, "UnhealthyAllocs");
                    var groupCanaries = Int(g.Value, "DesiredCanaries");
                    canaries += groupCanaries;
                    if (groupCanaries > 0 && !(g.Value.TryGetProperty("Promoted", out var p) && p.ValueKind == JsonValueKind.True))
                    {
                        promoted = false;
                    }
                }
            }

            result.Add(new NomadDeploymentInfo(
                d.TryGetProperty("JobVersion", out var jv) && jv.ValueKind == JsonValueKind.Number ? jv.GetInt64() : -1,
                d.TryGetProperty("Status", out var st) ? st.GetString() ?? "" : "",
                d.TryGetProperty("StatusDescription", out var sd) ? sd.GetString() : null,
                desired, healthy, unhealthy,
                d.TryGetProperty("CreateIndex", out var ci) && ci.ValueKind == JsonValueKind.Number ? ci.GetInt64() : 0)
            {
                Id = d.TryGetProperty("ID", out var id) ? id.GetString() : null,
                DesiredCanaries = canaries,
                Promoted = canaries == 0 || promoted
            });
        }

        return [.. result.OrderByDescending(r => r.JobVersion).ThenByDescending(r => r.CreateIndex)];

        static int Int(JsonElement e, string name)
            => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
    }

    /// <summary>Promotes every canary of a deployment (POST /v1/deployment/promote/:id).</summary>
    public async Task PromoteDeploymentAsync(string deploymentId, CancellationToken ct = default)
    {
        var resp = await _http.PostAsJsonAsync($"v1/deployment/promote/{Uri.EscapeDataString(deploymentId)}?{Ns}",
            new { DeploymentID = deploymentId, All = true }, ct);
        await EnsureSuccessAsync(resp, $"promote deployment {deploymentId}", ct);
    }

    /// <summary>
    /// Marks a deployment failed (POST /v1/deployment/fail/:id), which stops its canaries and, with
    /// auto_revert, makes Nomad go back to the last stable version.
    /// </summary>
    public async Task FailDeploymentAsync(string deploymentId, CancellationToken ct = default)
    {
        var resp = await _http.PostAsJsonAsync($"v1/deployment/fail/{Uri.EscapeDataString(deploymentId)}?{Ns}",
            new { DeploymentID = deploymentId }, ct);
        await EnsureSuccessAsync(resp, $"fail deployment {deploymentId}", ct);
    }

    /// <summary>
    /// Reverts the job to <paramref name="version"/> (POST /v1/job/:id/revert). Nomad registers the
    /// old spec as a new job version, which then rolls out like any other.
    /// </summary>
    public async Task RevertJobAsync(string jobId, long version, CancellationToken ct = default)
    {
        var resp = await _http.PostAsJsonAsync($"v1/job/{Uri.EscapeDataString(jobId)}/revert?{Ns}",
            new { JobID = jobId, JobVersion = version }, ct);
        await EnsureSuccessAsync(resp, $"revert {jobId} to version {version}", ct);
    }

    /// <summary>
    /// The items of the Nomad Variable at <paramref name="path"/>, or null when it doesn't exist.
    /// The values are secrets: keep them in memory only.
    /// </summary>
    public async Task<Dictionary<string, string>?> GetVariableItemsAsync(string path, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/var/{EscapePath(path)}?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, $"read variable {path}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var items = new Dictionary<string, string>();
        if (doc.RootElement.TryGetProperty("Items", out var el) && el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                items[p.Name] = p.Value.GetString() ?? "";
            }
        }

        return items;
    }

    /// <summary>
    /// Paths of the variables under <paramref name="prefix"/> (GET /v1/vars?prefix=…), the last written first.
    /// No values.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListVariablePathsAsync(string prefix, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/vars?prefix={Uri.EscapeDataString(prefix)}&{Ns}", ct);
        await EnsureSuccessAsync(resp, $"list variables under {prefix}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var variables = new List<(string Path, long ModifyIndex)>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in doc.RootElement.EnumerateArray())
            {
                if (v.TryGetProperty("Path", out var p) && p.GetString() is { } path)
                {
                    variables.Add((path, v.TryGetProperty("ModifyIndex", out var index) && index.ValueKind == JsonValueKind.Number ? index.GetInt64() : 0));
                }
            }
        }

        return [.. variables.OrderByDescending(v => v.ModifyIndex).Select(v => v.Path)];
    }

    public async Task DeleteVariableAsync(string path, CancellationToken ct = default)
    {
        var resp = await _http.DeleteAsync($"v1/var/{EscapePath(path)}?{Ns}", ct);
        await EnsureSuccessAsync(resp, $"delete variable {path}", ct);
    }

    // ── Host volumes ──────────────────────────────────────────────────────────

    /// <summary>The namespace's dynamic host volumes (GET /v1/volumes?type=host). Volumes from a client's configuration aren't listed.</summary>
    public async Task<IReadOnlyList<NomadHostVolume>> ListHostVolumesAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/volumes?type=host&{Ns}", ct);
        await EnsureSuccessAsync(resp, "list host volumes", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return
        [
            .. doc.RootElement.EnumerateArray().Select(v => new NomadHostVolume(
                v.TryGetProperty("ID", out var id) ? id.GetString() ?? "" : "",
                v.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "",
                v.TryGetProperty("State", out var s) ? s.GetString() : null))
        ];
    }

    /// <summary>
    /// Creates a dynamic host volume in the namespace with Nomad's default plugin (a folder on the
    /// node) on a node that meets <paramref name="constraints"/> (PUT /v1/volume/host/create). Returns its ID.
    /// </summary>
    public async Task<string> CreateHostVolumeAsync(
        string name, IReadOnlyList<Api.NomadConstraint>? constraints, CancellationToken ct = default)
    {
        var volume = new JsonObject
        {
            ["Name"] = name,
            ["Namespace"] = NamespaceName,
            // Nomad's built-in plugin: a directory in the client's host_volumes_dir. Nomad requires a
            // plugin and a capability to create a volume, and places a job that mounts a volume read-only
            // only where the volume has the reader capability.
            ["PluginID"] = "mkdir",
            ["RequestedCapabilities"] = new JsonArray(
                new JsonObject { ["AccessMode"] = WriterAccess, ["AttachmentMode"] = "file-system" },
                new JsonObject { ["AccessMode"] = ReaderAccess, ["AttachmentMode"] = "file-system" })
        };
        if (constraints is { Count: > 0 })
        {
            volume["Constraints"] = JsonSerializer.SerializeToNode(constraints);
        }

        var resp = await _http.PutAsync($"v1/volume/host/create?{Ns}", JsonBody(new JsonObject { ["Volume"] = volume }), ct);
        await EnsureSuccessAsync(resp, $"create host volume {name}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("Volume", out var v) && v.TryGetProperty("ID", out var id)
            ? id.GetString() ?? ""
            : throw new HttpRequestException($"Nomad created host volume {name} but returned no ID.");
    }

    /// <summary>The access mode Nomad's scheduler looks for when a group asks for a host volume to write to.</summary>
    private const string WriterAccess = "single-node-writer";

    /// <summary>The access mode it looks for when a group asks for one read-only.</summary>
    private const string ReaderAccess = "single-node-reader-only";

    /// <summary>Access modes it only looks for when a group names them: any number of writers, or one.</summary>
    private const string MultiWriterAccess = "single-node-multi-writer";
    private const string SingleWriterAccess = "single-node-single-writer";

    /// <summary>
    /// Lets <paramref name="job"/> be placed with the host volumes it mounts, whatever single-node access
    /// they allow. Without an access mode, Nomad only places a group where the volume has the default one
    /// for reading or for writing, so a volume without that is asked for in a mode it does have. The task's
    /// own mount stays read-only where the AppHost says so. Returns false when that isn't known to work: a
    /// volume isn't a dynamic one, the token can't see it (Nomad then leaves it out of the list, without an
    /// error), or it doesn't allow what the job needs.
    /// </summary>
    private async Task<bool> RequestVolumeAccessAsync(JsonObject job, CancellationToken ct)
    {
        var requests = HostVolumeRequests(job);
        if (requests.Count == 0)
        {
            return true;
        }

        var known = true;
        try
        {
            var existing = await ListHostVolumesAsync(ct);
            foreach (var request in requests)
            {
                var modes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var volume in existing.Where(v => v.Name == (string?)request["Source"]))
                {
                    modes.UnionWith(await GetHostVolumeAccessModesAsync(volume.Id, ct));
                }

                known &= SetAccess(request, modes);
            }
        }
        catch (HttpRequestException ex)
        {
            // Nomad before 1.10 has no dynamic host volumes, only those in the clients' configuration.
            _logger.LogDebug(ex, "Could not read the access modes of the host volumes of {Job}.", (string?)job["ID"]);
            return false;
        }

        return known;
    }

    private static bool SetAccess(JsonObject request, HashSet<string> modes)
    {
        var readOnly = (bool?)request["ReadOnly"] == true;
        string[] usable = readOnly
            ? [ReaderAccess, WriterAccess, MultiWriterAccess, SingleWriterAccess]
            : [WriterAccess, MultiWriterAccess, SingleWriterAccess];
        switch (usable.FirstOrDefault(modes.Contains))
        {
            case null:
                return false;
            case WriterAccess when readOnly:
                // Nomad never gives this mode to a group that asks for it read-only.
                request["ReadOnly"] = false;
                break;
            case MultiWriterAccess:
                request["AccessMode"] = MultiWriterAccess;
                break;
            case SingleWriterAccess:
                request["AccessMode"] = SingleWriterAccess;
                break;
        }

        return true;
    }

    private static List<JsonObject> HostVolumeRequests(JsonObject job)
        => [.. (job["TaskGroups"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(g => (g["Volumes"] as JsonObject ?? []).Select(v => v.Value).OfType<JsonObject>())
            .Where(v => (string?)v["Type"] == "host")];

    /// <summary>
    /// Asks Nomad whether the volumes of <paramref name="job"/>, about to be registered, keep it from being
    /// placed, and warns when they do: otherwise that only shows as a job that stays pending.
    /// </summary>
    private async Task WarnAboutUnplaceableVolumesAsync(JsonObject job, CancellationToken ct)
    {
        try
        {
            using var plan = await PlanAsync(job, ct);
            if (!plan.RootElement.TryGetProperty("FailedTGAllocs", out var failed) || failed.ValueKind != JsonValueKind.Object ||
                !failed.EnumerateObject().Any(g => LacksVolumes(g.Value)))
            {
                return;
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Could not check whether {Job} can be placed with its volumes.", (string?)job["ID"]);
            return;
        }

        _logger.LogWarning(
            "Nomad can't place {Job}: no node that suits it has its host volumes ({Volumes}) with the access it needs. Check that " +
            "they exist and are ready. If they do, the token may not be allowed to see them (host-volume-read in the namespace), " +
            "so Deployify can't ask for the access mode they have.",
            (string?)job["ID"], string.Join(", ", HostVolumeRequests(job).Select(v => (string?)v["Source"]).Distinct()));

        // With a node out of resources, one does have the volumes.
        static bool LacksVolumes(JsonElement group)
            => group.TryGetProperty("ConstraintFiltered", out var filtered) && filtered.ValueKind == JsonValueKind.Object &&
               filtered.TryGetProperty("missing compatible host volumes", out _) &&
               !(group.TryGetProperty("NodesExhausted", out var exhausted) && exhausted.GetInt32() > 0);
    }

    private async Task<JsonDocument> PlanAsync(JsonObject job, CancellationToken ct)
    {
        var resp = await _http.PostAsync($"v1/job/{Uri.EscapeDataString((string?)job["ID"] ?? "")}/plan?{Ns}",
            JsonBody(new JsonObject { ["Job"] = InRegion(job).DeepClone(), ["Diff"] = true }), ct);
        await EnsureSuccessAsync(resp, "plan", ct);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>The access modes of a host volume's capabilities; none when Nomad doesn't know the volume.</summary>
    private async Task<IReadOnlyList<string>> GetHostVolumeAccessModesAsync(string id, CancellationToken ct)
    {
        var resp = await _http.GetAsync($"v1/volume/host/{Uri.EscapeDataString(id)}?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return [];
        }

        await EnsureSuccessAsync(resp, $"read host volume {id}", ct);
        var volume = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject;
        return [.. (volume?["RequestedCapabilities"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => (string?)c["AttachmentMode"] is null or "" or "file-system") // what the scheduler looks for
            .Select(c => (string?)c["AccessMode"]).OfType<string>()];
    }

    /// <summary>A host volume's state ("pending", "ready", "unavailable"), or null when Nomad doesn't know it.</summary>
    public async Task<string?> GetHostVolumeStateAsync(string id, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/volume/host/{Uri.EscapeDataString(id)}?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, $"read host volume {id}", ct);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("State", out var s) ? s.GetString() : null;
    }

    /// <summary>Deletes a dynamic host volume and its data (DELETE /v1/volume/host/:id). Fails while an allocation uses it.</summary>
    public async Task DeleteHostVolumeAsync(string id, CancellationToken ct = default)
    {
        var resp = await _http.DeleteAsync($"v1/volume/host/{Uri.EscapeDataString(id)}?{Ns}", ct);
        await EnsureSuccessAsync(resp, $"delete host volume {id}", ct);
    }

    // ── Resource server ───────────────────────────────────────────────────────

    /// <summary>Raw JSON of every job in the namespace with its meta (GET /v1/jobs?meta=true). Throws when Nomad can't be reached.</summary>
    public async Task<string> GetJobListJsonAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/jobs?{Ns}&meta=true", ct);
        await EnsureSuccessAsync(resp, "list jobs", ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>Raw JSON of one job (GET /v1/job/:id), or null when Nomad doesn't know it.</summary>
    public async Task<string?> GetJobJsonAsync(string jobId, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/job/{Uri.EscapeDataString(jobId)}?{Ns}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, $"read job {jobId}", ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// Raw JSON of every allocation in the namespace, with task states and allocated ports
    /// (GET /v1/allocations?resources=true): one request however many jobs there are.
    /// </summary>
    public async Task<string> GetAllocationsJsonAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/allocations?{Ns}&resources=true&task_states=true", ct);
        await EnsureSuccessAsync(resp, "list allocations", ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>The job's allocations, any status (GET /v1/job/:id/allocations), as JSON.</summary>
    public async Task<string> GetJobAllocationsJsonAsync(string jobId, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/job/{Uri.EscapeDataString(jobId)}/allocations?{Ns}", ct);
        await EnsureSuccessAsync(resp, $"list allocations of job {jobId}", ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    /// <summary>
    /// Lines of a task's stdout or stderr (GET /v1/client/fs/logs/:alloc_id, plain text), starting
    /// <paramref name="bytesFromEnd"/> bytes before the end (a first line that is cut off is dropped), at
    /// the end when 0, or at the start of the oldest log file Nomad keeps when null; with
    /// <paramref name="follow"/> keeps streaming until cancelled.
    /// </summary>
    public async IAsyncEnumerable<string> StreamTaskLogLinesAsync(
        string allocId, string task, bool stderr, bool follow, long? bytesFromEnd,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var skipFirst = false;
        if (bytesFromEnd is { } n and > 0)
        {
            // Nomad doesn't say when a log is shorter than that, and its first line then isn't cut off. So one
            // byte more is asked for: no more than n bytes is the whole log. Otherwise that byte is from before
            // the window, and what comes up to the first line break is the line to drop (nothing, when the
            // byte is a line break itself).
            byte[] window;
            using (var tail = await OpenTaskLogAsync(allocId, task, stderr, follow: false, n + 1, ct))
            {
                if (tail is null)
                {
                    yield break;
                }

                window = await tail.Content.ReadAsByteArrayAsync(ct);
            }

            skipFirst = window.Length > n;
            if (!follow)
            {
                using var lines = new StreamReader(new MemoryStream(window), Encoding.UTF8);
                while (await lines.ReadLineAsync(ct) is { } line)
                {
                    if (!skipFirst)
                    {
                        yield return line;
                    }

                    skipFirst = false;
                }

                yield break;
            }

            bytesFromEnd = skipFirst ? n + 1 : null;
        }

        using var resp = await OpenTaskLogAsync(allocId, task, stderr, follow, bytesFromEnd, ct);
        if (resp is null)
        {
            yield break;
        }

        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(body, Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!skipFirst)
            {
                yield return line;
            }

            skipFirst = false;
        }
    }

    /// <summary>A task's log from Nomad, or null when the task never wrote to this stream or its allocation's files are gone.</summary>
    private async Task<HttpResponseMessage?> OpenTaskLogAsync(
        string allocId, string task, bool stderr, bool follow, long? bytesFromEnd, CancellationToken ct)
    {
        var origin = bytesFromEnd is { } n
            ? $"&origin=end&offset={n.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
            : "&origin=start&offset=0";
        var url = $"v1/client/fs/logs/{Uri.EscapeDataString(allocId)}?{Ns}&task={Uri.EscapeDataString(task)}" +
                  $"&type={(stderr ? "stderr" : "stdout")}&follow={(follow ? "true" : "false")}{origin}&plain=true";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // Headers only: the body is a stream that stays open while following.
        var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                resp.Dispose();
                return null;
            }

            await EnsureSuccessAsync(resp, $"read logs of allocation {allocId}", ct);
            return resp;
        }
        catch
        {
            resp.Dispose();
            throw;
        }
    }

    /// <summary>Restarts every task of an allocation in place (POST /v1/client/allocation/:id/restart).</summary>
    public async Task RestartAllocationAsync(string allocId, CancellationToken ct = default)
    {
        var resp = await _http.PostAsJsonAsync($"v1/client/allocation/{Uri.EscapeDataString(allocId)}/restart?{Ns}",
            new { AllTasks = true }, ct);
        await EnsureSuccessAsync(resp, $"restart allocation {allocId}", ct);
    }

    /// <summary>Stops an allocation so the scheduler places a replacement (POST /v1/allocation/:id/stop).</summary>
    public async Task StopAllocationAsync(string allocId, CancellationToken ct = default)
    {
        var resp = await _http.PostAsync($"v1/allocation/{Uri.EscapeDataString(allocId)}/stop?{Ns}", null, ct);
        await EnsureSuccessAsync(resp, $"stop allocation {allocId}", ct);
    }

    /// <summary>
    /// Starts a stopped job again by registering its current spec with <c>Stop = false</c>, which is
    /// what <c>nomad job start</c> does.
    /// </summary>
    public async Task StartJobAsync(string jobId, CancellationToken ct = default)
    {
        var json = await GetJobJsonAsync(jobId, ct)
                   ?? throw new HttpRequestException($"Nomad doesn't know job {jobId}.");
        var job = JsonNode.Parse(json)!.AsObject();
        job["Stop"] = false;
        var resp = await _http.PostAsync($"v1/jobs?{Ns}",
            new StringContent(new JsonObject { ["Job"] = job }.ToJsonString(), Encoding.UTF8, "application/json"), ct);
        await EnsureSuccessAsync(resp, $"start job {jobId}", ct);
    }

    private static string EscapePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    public void Dispose() => _http.Dispose();

    /// <summary>Reads a job file, with the registry password placeholder swapped for the real secret.</summary>
    private Task<(string JobId, JsonObject Job)> ReadJobAsync(string jobPath, CancellationToken ct)
        => NomadJobFile.ReadAsync(jobPath, _registryPassword, ct);

    /// <summary>Reads a job file, with the registry password and the secrets revision filled in.</summary>
    private Task<(string JobId, JsonObject Job)> ReadJobAsync(string jobPath, string? secretsRevision, CancellationToken ct)
        => NomadJobFile.ReadAsync(jobPath, _registryPassword, secretsRevision, ct);

    /// <summary>
    /// For a job whose tasks read the registry password with a <c>secret</c> block
    /// (<see cref="RegistryAuthMode.Secret"/>): refuses a Nomad too old for the block, which would
    /// silently drop it, and with <paramref name="write"/> stores the password where the block reads it.
    /// </summary>
    private async Task EnsureRegistrySecretAsync(JsonObject job, bool write, CancellationToken ct)
    {
        var paths = RegistryCredentials.VariablePaths(job);
        if (paths.Length == 0)
        {
            return;
        }

        if (!await KnowsSecretBlockAsync(ct))
        {
            throw new InvalidOperationException(
                "This Nomad can't read the registry password from a secret block, which needs Nomad 1.11 or later. " +
                "Set registryAuth to \"Client\" (credentials in the Nomad clients' Docker or Podman plugin configuration) or \"JobSpec\" (the password in the job, where anyone " +
                "who can read the job sees it).");
        }

        if (!write)
        {
            return;
        }

        var password = _registryPassword
                       ?? throw new InvalidOperationException("The job reads a registry password, but registryPassword isn't set.");
        RegistryCredentials.CheckPassword(password);
        foreach (var path in paths)
        {
            var current = await GetVariableItemsAsync(path, ct);
            if (current is not { Count: 1 } || !current.TryGetValue(RegistryCredentials.PasswordKey, out var stored) || stored != password)
            {
                await PutVariableAsync(path, new Dictionary<string, string> { [RegistryCredentials.PasswordKey] = password }, ct);
            }
        }
    }


    /// <summary>
    /// Whether Nomad knows a task's <c>secret</c> block (1.11 or later), asked by having it parse one
    /// (POST /v1/jobs/parse). That takes no more than the submit-job a deploy needs anyway; reading the
    /// agent's version takes agent:read.
    /// </summary>
    private async Task<bool> KnowsSecretBlockAsync(CancellationToken ct)
    {
        if (_knowsSecretBlock is { } known)
        {
            return known;
        }

        var resp = await _http.PostAsync($"v1/jobs/parse?{Ns}", JsonBody(new JsonObject { ["JobHCL"] = SecretBlockJob }), ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest &&
            (await resp.Content.ReadAsStringAsync(ct)).Contains("Blocks of type \"secret\"", StringComparison.Ordinal))
        {
            _knowsSecretBlock = false;
            return false;
        }

        await EnsureSuccessAsync(resp, "parse a job", ct);
        _knowsSecretBlock = true;
        return true;
    }

    private bool? _knowsSecretBlock;

    private const string SecretBlockJob = """
        job "check" {
          group "check" {
            task "check" {
              driver = "docker"
              secret "check" {
                provider = "nomad"
                path     = "nomad/jobs/check"
              }
            }
          }
        }
        """;

    /// <summary>
    /// Refuses to replace a job that isn't this environment's: one with the same ID that Deployify
    /// didn't create, or that carries another environment's prefix (see <see cref="NomadJobNames"/>).
    /// Submitting would overwrite it and mark it as this environment's, for prune and destroy to delete.
    /// </summary>
    public async Task EnsureNotForeignAsync(string jobId, CancellationToken ct = default)
    {
        if (await GetJobJsonAsync(jobId, ct) is { } existing)
        {
            EnsureNotForeign(jobId, existing);
        }
    }

    /// <summary><see cref="EnsureNotForeignAsync"/> for a job already read (GET /v1/job/:id).</summary>
    public void EnsureNotForeign(string jobId, string jobJson)
    {
        using var doc = JsonDocument.Parse(jobJson);
        if (Names.ForeignReason(jobId, NomadJobNames.ReadMeta(doc.RootElement)) is { } reason)
        {
            throw new InvalidOperationException(reason);
        }
    }

    /// <summary>
    /// The jobs in the namespace, whatever their status, that aren't this environment's, each with why
    /// Deployify won't replace it. Throws when Nomad can't be reached.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetForeignJobsAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"v1/jobs?{Ns}&meta=true", ct);
        await EnsureSuccessAsync(resp, "list jobs", ct);
        var jobs = await resp.Content.ReadFromJsonAsync<List<NomadJobStub>>(ct) ?? [];
        var foreign = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (Names.ForeignReason(job.Id, job.Meta) is { } reason)
            {
                foreign[job.Id] = reason;
            }
        }

        return foreign;
    }

    /// <summary>
    /// <paramref name="job"/> in the configured region, unless it names one itself. Without a region
    /// a job runs in the region of the server it was sent to.
    /// </summary>
    private JsonObject InRegion(JsonObject job)
    {
        if (_region is not null && job["Region"] is null)
        {
            job["Region"] = _region;
        }

        return job;
    }

    private static StringContent JsonBody(JsonObject body)
        => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    /// <summary>Throws with Nomad's own error text instead of a bare status code.</summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string action, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        var body = await resp.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException(
            $"Nomad {action} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body.Trim()}", null, resp.StatusCode);
    }

    private sealed class NomadJobStub
    {
        [JsonPropertyName("ID")] public string Id { get; init; } = string.Empty;
        [JsonPropertyName("Status")] public string? Status { get; init; }
        [JsonPropertyName("Stop")] public bool Stop { get; init; }
        [JsonPropertyName("Meta")] public Dictionary<string, string>? Meta { get; init; }
    }
}

/// <summary>The parts of a Nomad job the rollout needs.</summary>
public sealed record NomadJobInfo(long Version, string Status, bool Stop, string? Type = null)
{
    /// <summary>A run-once job's run (see <see cref="NomadJobRuns"/>), not a service.</summary>
    public bool IsBatch => Type == "batch";

    /// <summary>
    /// The allocations its groups ask for, or null when Nomad didn't say. With 0, Nomad creates no
    /// deployment and calls the job dead, although it isn't stopped.
    /// </summary>
    public int? Count { get; init; }
}

/// <summary>A dynamic host volume, as GET /v1/volumes?type=host lists it.</summary>
public sealed record NomadHostVolume(string Id, string Name, string? State);

/// <summary>One deployment of a job, with its task groups' allocation counts added up.</summary>
public sealed record NomadDeploymentInfo(
    long JobVersion,
    string Status,
    string? StatusDescription,
    int DesiredTotal,
    int HealthyAllocs,
    int UnhealthyAllocs,
    long CreateIndex)
{
    public string? Id { get; init; }

    /// <summary>Canaries the deployment places next to the old allocations (0 for a rolling update).</summary>
    public int DesiredCanaries { get; init; }

    /// <summary>False while the deployment's canaries wait for promotion.</summary>
    public bool Promoted { get; init; } = true;

    /// <summary>Canaries placed and waiting for <c>promote</c>.</summary>
    public bool AwaitingPromotion => Status == "running" && DesiredCanaries > 0 && !Promoted;
}
