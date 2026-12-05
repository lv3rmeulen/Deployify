using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Railway.Tests;

/// <summary>
/// An in-memory Railway project. Preview drops variable sets whose value matches the real
/// (unmasked) value, the way Railway does; apply creates services, volumes and buckets, records the
/// partial's ownership, and starts a deployment for every changed service.
/// </summary>
internal sealed class FakeRailwayApi : IRailwayApi
{
    public const string EnvironmentId = "env-prod";

    private int _nextId = 1;

    public List<string> Calls { get; } = [];

    public List<RailwayEnvironmentRef> Environments { get; } = [new(EnvironmentId, "prod")];

    public List<RailwayService> Services { get; } = [];

    public List<RailwayNamed> Volumes { get; } = [];

    public List<RailwayNamed> Buckets { get; } = [];

    public JsonObject Config { get; } = new() { ["services"] = new JsonObject() };

    /// <summary>Ownership by address; null makes the environment report no <c>iacPartials</c> at all.</summary>
    public Dictionary<string, string>? Partials { get; set; } = new(StringComparer.Ordinal);

    public string Etag { get; set; } = "etag-1";

    public JsonObject? Staged { get; set; }

    public RailwayScope? TokenScope { get; set; }

    public string? PingError { get; set; }

    /// <summary>The real values of masked variables, by (service name, key).</summary>
    public Dictionary<(string Service, string Key), string> RealValues { get; } = [];

    /// <summary>Variables whose values the environment config masks, as Railway does for secrets.</summary>
    public HashSet<(string Service, string Key)> Masked { get; } = [];

    public JsonArray PreviewDiagnostics { get; } = [];

    public string ApplyStatus { get; set; } = "applied";

    /// <summary>The status new deployments end in.</summary>
    public string DeploymentStatus { get; set; } = "SUCCESS";

    /// <summary>Every deployment, newest last, by ID.</summary>
    public List<RailwayDeployment> History { get; } = [];

    public Dictionary<string, List<RailwayLogLine>> Logs { get; } = [];

    public List<JsonObject> Previewed { get; } = [];

    public List<(JsonObject ChangeSet, string Etag)> Applied { get; } = [];

    public List<(string ServiceId, int Port)> Domains { get; } = [];

    public Dictionary<string, List<RailwayCustomDomain>> CustomDomains { get; } = [];

    public List<string> Rollbacks { get; } = [];

    public List<string> Removed { get; } = [];

    public List<string> DeletedVolumes { get; } = [];

    public List<string> DeletedBuckets { get; } = [];

    public List<string> DeletedEnvironments { get; } = [];

    /// <summary>Runs after each preview, e.g. to change the environment behind the plan's back.</summary>
    public Action? AfterPreview { get; set; }

    /// <summary>The latest deployment of each service, by service name.</summary>
    public IReadOnlyDictionary<string, RailwayDeployment> Latest
        => History.GroupBy(d => d.ServiceName).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    /// <summary>Adds a service as it would be in Railway, optionally owned by a partial and made from a template.</summary>
    public string AddService(string name, JsonObject config, string? owner = null, string type = "service", bool template = false)
    {
        var id = $"svc-{_nextId++}";
        Services.Add(new RailwayService(id, name, template ? "tpl" : null));
        ((JsonObject)Config["services"]!)[id] = config;
        if (owner is not null)
        {
            Partials![$"{type}.{name}"] = owner;
        }

        Deploy(name, "SUCCESS");
        return id;
    }

    public string AddVolume(string name, string? owner = null)
    {
        var id = $"vol-{_nextId++}";
        Volumes.Add(new RailwayNamed(id, name));
        Section("volumes")[id] = new JsonObject();
        if (owner is not null)
        {
            Partials![$"volume.{name}"] = owner;
        }

        return id;
    }

    public string AddBucket(string name, string region = "ams", string? owner = null)
    {
        var id = $"bkt-{_nextId++}";
        Buckets.Add(new RailwayNamed(id, name));
        Section("buckets")[id] = new JsonObject { ["region"] = region };
        if (owner is not null)
        {
            Partials![$"bucket.{name}"] = owner;
        }

        return id;
    }

    /// <summary>Starts a deployment of the service that ends in <paramref name="status"/>.</summary>
    public RailwayDeployment Deploy(string name, string status)
    {
        var service = Services.Single(s => s.Name == name);
        var deployment = new RailwayDeployment(service.Id, name, $"dep-{_nextId++}", status);
        History.Add(deployment);
        return deployment;
    }

    public void SetStatus(string deploymentId, string status)
    {
        var index = History.FindIndex(d => d.DeploymentId == deploymentId);
        History[index] = History[index] with { Status = status };
    }

    public JsonObject ServiceConfig(string name) => (JsonObject)Config["services"]![Services.Single(s => s.Name == name).Id]!;

    private JsonObject Section(string name)
        => Config[name] as JsonObject ?? (JsonObject)(Config[name] = new JsonObject());

    private JsonObject Variables(string name)
        => ServiceConfig(name)["variables"] as JsonObject ?? (JsonObject)(ServiceConfig(name)["variables"] = new JsonObject());

    /// <summary>A created resource as Railway's environment config shows it: variables become <c>{ value }</c>, volumes are mounted by ID.</summary>
    private JsonObject ConfigFrom(JsonObject resource)
    {
        var config = new JsonObject { ["source"] = new JsonObject { ["image"] = resource["source"]!["image"]!.DeepClone() } };
        if (resource["deploy"] is JsonObject deploy)
        {
            var copy = (JsonObject)deploy.DeepClone();
            copy.Remove("registryCredentials");
            config["deploy"] = copy;
        }

        if (resource["variables"] is JsonObject variables)
        {
            config["variables"] = new JsonObject(variables.Select(kv =>
                KeyValuePair.Create(kv.Key, (JsonNode?)new JsonObject { ["value"] = kv.Value!["value"]!.DeepClone() })));
        }

        if (resource["networking"] is JsonObject networking)
        {
            config["networking"] = networking.DeepClone();
        }

        if (resource["volumeAttachments"] is JsonObject attachments)
        {
            config["volumeMounts"] = Mounts(attachments);
        }

        return config;
    }

    private JsonObject Mounts(JsonObject attachments)
        => new(attachments.Select(kv => KeyValuePair.Create(
            Volumes.Single(v => $"volume.{v.Name}" == kv.Value!["volume"]!.GetValue<string>()).Id,
            (JsonNode?)new JsonObject { ["mountPath"] = kv.Value!["mountPath"]!.DeepClone() })));

    /// <summary>A sparse patch: keys in <paramref name="after"/> replace, a null removes.</summary>
    private static JsonNode? Merge(JsonNode? before, JsonNode? after)
    {
        if (before is not JsonObject b || after is not JsonObject a)
        {
            return after?.DeepClone();
        }

        var result = (JsonObject)b.DeepClone();
        foreach (var (key, value) in a)
        {
            if (value is null)
            {
                result.Remove(key);
            }
            else
            {
                result[key] = Merge(result[key], value);
            }
        }

        return result;
    }

    // ── IRailwayApi ───────────────────────────────────────────────────────────

    public Task<string?> PingAsync(string? projectId, CancellationToken ct)
    {
        Calls.Add($"ping {projectId}");
        return Task.FromResult(PingError);
    }

    public Task<RailwayScope> GetProjectTokenScopeAsync(CancellationToken ct)
        => Task.FromResult(TokenScope ?? throw new RailwayApiException("not a project token"));

    public Task<IReadOnlyList<RailwayEnvironmentRef>> ListEnvironmentsAsync(string projectId, CancellationToken ct)
    {
        Calls.Add($"environments {projectId}");
        return Task.FromResult<IReadOnlyList<RailwayEnvironmentRef>>([.. Environments]);
    }

    public Task<IReadOnlyList<RailwayService>> ListServicesAsync(string projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayService>>([.. Services]);

    public Task<RailwayEnvironmentSnapshot> GetEnvironmentAsync(string environmentId, CancellationToken ct)
    {
        Calls.Add($"environment {environmentId}");
        var config = (JsonObject)Config.DeepClone();
        foreach (var (service, key) in Masked)
        {
            var id = Services.Single(s => s.Name == service).Id;
            if (config["services"]![id]!["variables"]?[key] is JsonObject variable)
            {
                RealValues[(service, key)] = variable["value"]!.GetValue<string>();
                variable["value"] = "*****";
            }
        }

        return Task.FromResult(new RailwayEnvironmentSnapshot(
            environmentId, Environments.First(e => e.Id == environmentId).Name, RailwayFixtures.ProjectId,
            config, Etag, Partials is null ? null : new Dictionary<string, string>(Partials)));
    }

    public Task<JsonObject?> GetStagedPatchAsync(string environmentId, CancellationToken ct) => Task.FromResult(Staged);

    public Task<IReadOnlyList<RailwayDeployment>> ListLatestDeploymentsAsync(string environmentId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayDeployment>>([.. Latest.Values]);

    public Task<JsonObject> PreviewChangeSetAsync(string environmentId, JsonObject changeSet, CancellationToken ct)
    {
        Previewed.Add((JsonObject)changeSet.DeepClone());
        var kept = new JsonArray();
        foreach (var change in changeSet["changes"]!.AsArray().OfType<JsonObject>())
        {
            if (change["kind"]!.GetValue<string>() == "variable.set")
            {
                var name = change["address"]!.GetValue<string>().Split('.', 2)[1];
                var key = change["variable"]!.GetValue<string>();
                if (RealValues.TryGetValue((name, key), out var real) && real == change["after"]!["value"]!.GetValue<string>())
                {
                    continue;
                }
            }

            kept.Add(change.DeepClone());
        }

        AfterPreview?.Invoke();
        return Task.FromResult(new JsonObject
        {
            ["changeSet"] = new JsonObject { ["version"] = 1, ["changes"] = kept },
            ["diagnostics"] = PreviewDiagnostics.DeepClone(),
            ["effects"] = new JsonArray()
        });
    }

    public Task<RailwayApplyResult> ApplyChangeSetAsync(
        string environmentId, JsonObject changeSet, string baseConfigEtag, string commitMessage, CancellationToken ct)
    {
        Applied.Add(((JsonObject)changeSet.DeepClone(), baseConfigEtag));
        if (baseConfigEtag != Etag)
        {
            throw new RailwayApiException("Environment config changed since the plan was made");
        }

        if (ApplyStatus == "applied")
        {
            var touched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var change in changeSet["changes"]!.AsArray().OfType<JsonObject>())
            {
                var address = change["address"]!.GetValue<string>();
                var (type, name) = (address.Split('.', 2)[0], address.Split('.', 2)[1]);
                switch (change["kind"]!.GetValue<string>())
                {
                    case "resource.create" when type == "volume":
                        AddVolume(name);
                        continue;
                    case "resource.create" when type == "bucket":
                        AddBucket(name, change["resource"]!["config"]!["region"]!.GetValue<string>());
                        continue;
                    case "resource.create":
                        var id = $"svc-{_nextId++}";
                        Services.Add(new RailwayService(id, name, type == "database" ? "tpl" : null));
                        ((JsonObject)Config["services"]!)[id] = ConfigFrom((JsonObject)change["resource"]!);
                        break;
                    case "resource.update" when change["field"]!.GetValue<string>() == "volumeAttachments":
                        ServiceConfig(name)["volumeMounts"] = Mounts((JsonObject)change["after"]!);
                        break;
                    case "resource.update":
                        var field = change["field"]!.GetValue<string>();
                        ServiceConfig(name)[field] = Merge(ServiceConfig(name)[field], change["after"]);
                        break;
                    case "variable.set":
                        Variables(name)[change["variable"]!.GetValue<string>()] =
                            new JsonObject { ["value"] = change["after"]!["value"]!.DeepClone() };
                        break;
                    case "variable.delete":
                        Variables(name).Remove(change["variable"]!.GetValue<string>());
                        break;
                    case "resource.delete":
                        var gone = Services.Single(s => s.Name == name);
                        Services.Remove(gone);
                        ((JsonObject)Config["services"]!).Remove(gone.Id);
                        History.RemoveAll(d => d.ServiceName == name);
                        Partials?.Remove(address);
                        continue;
                }

                touched.Add(name);
            }

            foreach (var address in changeSet["declared"]?.AsArray().Select(a => a!.GetValue<string>()) ?? [])
            {
                Partials![address] = changeSet["partial"]!.GetValue<string>();
            }

            foreach (var name in touched)
            {
                Deploy(name, DeploymentStatus);
            }

            Etag = $"etag-{_nextId++}";
        }

        return Task.FromResult(new RailwayApplyResult(
            "apply-1", ApplyStatus,
            ApplyStatus == "failed" ? [new JsonObject { ["summary"] = "Create service api", ["status"] = "failed" }] : [],
            ApplyStatus == "staged" ? "patch-1" : null, null));
    }

    public Task<RailwayApplyResult> GetChangeSetApplyAsync(string environmentId, string applyId, CancellationToken ct)
        => Task.FromResult(new RailwayApplyResult(applyId, ApplyStatus, [], null, null));

    public Task<string> CreateServiceDomainAsync(string environmentId, string serviceId, int targetPort, CancellationToken ct)
    {
        Domains.Add((serviceId, targetPort));
        var name = Services.Single(s => s.Id == serviceId).Name;
        var domain = $"{name}-production.up.railway.app";
        var networking = ServiceConfig(name)["networking"] as JsonObject ?? (JsonObject)(ServiceConfig(name)["networking"] = new JsonObject());
        networking["serviceDomains"] = new JsonObject { [domain] = new JsonObject { ["port"] = targetPort } };
        return Task.FromResult(domain);
    }

    public Task<RailwayEnvironmentRef> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct)
    {
        var env = new RailwayEnvironmentRef($"env-{_nextId++}", name, IsEphemeral: true);
        Environments.Add(env);
        Calls.Add($"create environment {name}");
        return Task.FromResult(env);
    }

    public Task DeleteEnvironmentAsync(string environmentId, CancellationToken ct)
    {
        DeletedEnvironments.Add(environmentId);
        Environments.RemoveAll(e => e.Id == environmentId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RailwayNamed>> ListVolumesAsync(string projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayNamed>>([.. Volumes]);

    public Task<IReadOnlyList<RailwayNamed>> ListBucketsAsync(string projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayNamed>>([.. Buckets]);

    public Task<RailwayBucketCredentials?> GetBucketCredentialsAsync(string projectId, string environmentId, string bucketId, CancellationToken ct)
    {
        var bucket = Buckets.Single(b => b.Id == bucketId);
        return Task.FromResult<RailwayBucketCredentials?>(new RailwayBucketCredentials(
            "https://storage.railway.app", $"key-{bucket.Name}", $"secret-{bucket.Name}", $"{bucket.Name}-x1y2", "auto", "virtual-hosted"));
    }

    public Task DeleteBucketAsync(string environmentId, string bucketId, CancellationToken ct)
    {
        DeletedBuckets.Add(bucketId);
        Section("buckets").Remove(bucketId);
        return Task.CompletedTask;
    }

    public Task DeleteVolumeAsync(string volumeId, CancellationToken ct)
    {
        DeletedVolumes.Add(volumeId);
        Section("volumes").Remove(volumeId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RailwayCustomDomain>> ListCustomDomainsAsync(string projectId, string environmentId, string serviceId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayCustomDomain>>([.. CustomDomains.GetValueOrDefault(serviceId) ?? []]);

    public Task<RailwayCustomDomain> CreateCustomDomainAsync(
        string projectId, string environmentId, string serviceId, string domain, int targetPort, CancellationToken ct)
    {
        var created = new RailwayCustomDomain($"cd-{_nextId++}", domain, targetPort, [$"CNAME {domain} → x1y2.up.railway.app"]);
        if (!CustomDomains.TryGetValue(serviceId, out var list))
        {
            CustomDomains[serviceId] = list = [];
        }

        list.Add(created);
        return Task.FromResult(created);
    }

    public Task<RailwayDeployment?> GetDeploymentAsync(string deploymentId, CancellationToken ct)
        => Task.FromResult(History.FirstOrDefault(d => d.DeploymentId == deploymentId));

    public Task<IReadOnlyList<RailwayDeployment>> ListDeploymentsAsync(string environmentId, string serviceId, int first, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RailwayDeployment>>([.. History.Where(d => d.ServiceId == serviceId).Reverse().Take(first)]);

    public Task RollbackDeploymentAsync(string deploymentId, CancellationToken ct)
    {
        Rollbacks.Add(deploymentId);
        var old = History.Single(d => d.DeploymentId == deploymentId);
        Deploy(old.ServiceName, "SUCCESS");
        return Task.CompletedTask;
    }

    public Task RemoveDeploymentAsync(string deploymentId, CancellationToken ct)
    {
        Removed.Add(deploymentId);
        SetStatus(deploymentId, "REMOVED");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RailwayLogLine>> GetDeploymentLogsAsync(string deploymentId, DateTimeOffset? since, int limit, CancellationToken ct)
    {
        Calls.Add($"logs {deploymentId} {since?.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)} {limit}");
        var lines = (Logs.GetValueOrDefault(deploymentId) ?? []).Where(l => since is null || l.Timestamp >= since).ToList();
        return Task.FromResult<IReadOnlyList<RailwayLogLine>>([.. lines.TakeLast(limit)]);
    }
}
