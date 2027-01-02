using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Render.Tests;

/// <summary>An in-memory Render workspace. Datastores come up available, deploys go live, unless told otherwise.</summary>
internal sealed class FakeRenderApi : IRenderApi
{
    private int _next;

    public List<string> Calls { get; } = [];

    public string? PingError { get; set; }

    public List<RenderOwner> Owners { get; } = [new("tea-acme", "Acme")];

    public Dictionary<string, RenderProject> Projects { get; } = [];

    public Dictionary<string, RenderEnvironment> Environments { get; } = [];

    public Dictionary<string, RenderService> Services { get; } = [];

    public Dictionary<string, Dictionary<string, string>> EnvVars { get; } = [];

    public Dictionary<string, List<string>> Domains { get; } = [];

    /// <summary>Postgres and Key Value, by ID; the kind is in the ID prefix (dpg-, red-).</summary>
    public Dictionary<string, RenderDatastore> Datastores { get; } = [];

    public Dictionary<string, JsonObject> Bodies { get; } = [];

    public Dictionary<string, RenderRegistryCredential> Credentials { get; } = [];

    /// <summary>Deploys by ID, with the service they belong to and the image they deploy.</summary>
    public Dictionary<string, (string ServiceId, string Image, RenderDeploy Deploy)> Deploys { get; } = [];

    /// <summary>What a new deploy ends in.</summary>
    public string DeployOutcome { get; set; } = "live";

    /// <summary>How many times a new datastore reads as "creating" before it is available.</summary>
    public int CreatingPolls { get; set; }

    public List<RenderLog> Logs { get; } = [];

    public List<RenderLogQuery> LogQueries { get; } = [];

    private string Id(string prefix) => $"{prefix}-{++_next:D4}";

    // ── Setup helpers ─────────────────────────────────────────────────────────

    public RenderEnvironment AddEnvironment(string project, string environment)
    {
        var p = Projects.Values.FirstOrDefault(x => x.Name == project) ?? new RenderProject(Id("prj"), project, []);
        var e = new RenderEnvironment(Id("evm"), environment, p.Id, [], [], []);
        Projects[p.Id] = p with { EnvironmentIds = [.. p.EnvironmentIds, e.Id] };
        Environments[e.Id] = e;
        return e;
    }

    public RenderService AddService(string name, string type, string? environmentId, Action<RenderService>? _ = null, string region = "frankfurt")
    {
        var service = new RenderService
        {
            Id = Id("srv"), Name = name, Slug = name + "-ab12", Type = type, ImagePath = "docker.io/library/nginx:1",
            Plan = "starter", Region = region, EnvironmentId = environmentId
        };
        Services[service.Id] = service;
        EnvVars[service.Id] = [];
        Domains[service.Id] = [];
        if (environmentId is not null)
        {
            Link(environmentId, service.Id);
        }

        return service;
    }

    public RenderDatastore AddDatastore(bool postgres, string name, string? environmentId, string plan = "basic_256mb")
    {
        var store = new RenderDatastore(Id(postgres ? "dpg" : "red"), name, "available", plan, "frankfurt", environmentId, postgres ? "17" : "8");
        Datastores[store.Id] = store;
        if (environmentId is not null)
        {
            Link(environmentId, store.Id);
        }

        return store;
    }

    private void Link(string environmentId, string id)
    {
        var e = Environments[environmentId];
        Environments[environmentId] = id[..3] switch
        {
            "srv" => e with { ServiceIds = [.. e.ServiceIds, id] },
            "dpg" => e with { PostgresIds = [.. e.PostgresIds, id] },
            _ => e with { KeyValueIds = [.. e.KeyValueIds, id] }
        };
    }

    public static RenderApiException Rejection(string message) => new(HttpStatusCode.BadRequest, message);

    // ── IRenderApi ────────────────────────────────────────────────────────────

    public Task<string?> PingAsync(CancellationToken ct) => Task.FromResult(PingError);

    public Task<IReadOnlyList<RenderOwner>> ListOwnersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RenderOwner>>(Owners);

    public Task<RenderProject?> FindProjectAsync(string ownerId, string name, CancellationToken ct)
        => Task.FromResult(Projects.Values.FirstOrDefault(p => p.Name == name));

    public Task<RenderProject> CreateProjectAsync(string ownerId, string name, string environment, CancellationToken ct)
    {
        Calls.Add($"create project {name}/{environment}");
        AddEnvironment(name, environment);
        return Task.FromResult(Projects.Values.Single(p => p.Name == name));
    }

    public Task<RenderEnvironment?> FindEnvironmentAsync(string projectId, string name, CancellationToken ct)
        => Task.FromResult(Environments.Values.FirstOrDefault(e => e.ProjectId == projectId && e.Name == name));

    public Task<RenderEnvironment> CreateEnvironmentAsync(string projectId, string name, CancellationToken ct)
    {
        Calls.Add($"create environment {name}");
        return Task.FromResult(AddEnvironment(Projects[projectId].Name, name));
    }

    public Task AddToEnvironmentAsync(string environmentId, IReadOnlyList<string> resourceIds, CancellationToken ct)
    {
        foreach (var id in resourceIds)
        {
            Calls.Add($"move {id}");
            Link(environmentId, id);
            if (Services.TryGetValue(id, out var s))
            {
                Services[id] = s with { EnvironmentId = environmentId };
            }
            else if (Datastores.TryGetValue(id, out var d))
            {
                Datastores[id] = d with { EnvironmentId = environmentId };
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RenderService>> FindServicesAsync(string ownerId, string name, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RenderService>>([.. Services.Values.Where(s => s.Name == name)]);

    public Task<IReadOnlyList<RenderService>> ListServicesAsync(string ownerId, string environmentId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RenderService>>([.. Services.Values.Where(s => s.EnvironmentId == environmentId)]);

    public Task<RenderService?> GetServiceAsync(string serviceId, CancellationToken ct) => Task.FromResult(Services.GetValueOrDefault(serviceId));

    public Task<(RenderService Service, string? DeployId)> CreateServiceAsync(JsonObject body, CancellationToken ct)
    {
        var name = body["name"]!.GetValue<string>();
        Calls.Add($"create service {name}");
        var details = body["serviceDetails"]!;
        var disk = details["disk"] is { } d
            ? new RenderDisk(Id("dsk"), d["name"]!.GetValue<string>(), d["mountPath"]!.GetValue<string>(), d["sizeGB"]!.GetValue<int>())
            : null;
        var type = body["type"]!.GetValue<string>();
        var service = AddService(name, type, body["environmentId"]?.GetValue<string>(), region: details["region"]!.GetValue<string>()) with
        {
            ImagePath = body["image"]!["imagePath"]!.GetValue<string>(),
            Plan = details["plan"]!.GetValue<string>(),
            NumInstances = details["numInstances"]!.GetValue<int>(),
            HealthCheckPath = details["healthCheckPath"]?.GetValue<string>() is { Length: > 0 } p ? p : null,
            Disk = disk,
            RegistryCredentialId = body["image"]!["registryCredentialId"]?.GetValue<string>(),
            RenderSubdomainPolicy = details["renderSubdomainPolicy"]?.GetValue<string>(),
            Url = type == "web_service" ? $"https://{name}-ab12.onrender.com" : null
        };
        Services[service.Id] = service;
        Bodies[service.Id] = body;
        EnvVars[service.Id] = (body["envVars"]?.AsArray() ?? [])
            .ToDictionary(e => e!["key"]!.GetValue<string>(), e => e!["value"]!.GetValue<string>());
        var deploy = StartDeploy(service.Id, service.ImagePath!);
        return Task.FromResult((service, (string?)deploy.Id));
    }

    public Task<RenderService> UpdateServiceAsync(string serviceId, JsonObject body, CancellationToken ct)
    {
        Calls.Add($"update service {Services[serviceId].Name}");
        var details = body["serviceDetails"]!;
        var s = Services[serviceId] with
        {
            Plan = details["plan"]?.GetValue<string>() ?? Services[serviceId].Plan,
            HealthCheckPath = details["healthCheckPath"] is { } h ? (h.GetValue<string>() is { Length: > 0 } p ? p : null) : Services[serviceId].HealthCheckPath,
            RenderSubdomainPolicy = details["renderSubdomainPolicy"]?.GetValue<string>() ?? Services[serviceId].RenderSubdomainPolicy,
            RegistryCredentialId = body["image"] is { } image ? image["registryCredentialId"]?.GetValue<string>() : Services[serviceId].RegistryCredentialId
        };
        Services[serviceId] = s;
        Bodies[serviceId] = body;
        return Task.FromResult(s);
    }

    public Task ScaleServiceAsync(string serviceId, int instances, CancellationToken ct)
    {
        Calls.Add($"scale {Services[serviceId].Name} {instances}");
        Services[serviceId] = Services[serviceId] with { NumInstances = instances };
        return Task.CompletedTask;
    }

    public Task DeleteServiceAsync(string serviceId, CancellationToken ct)
    {
        if (Services.Remove(serviceId, out var s))
        {
            Calls.Add($"delete service {s.Name}");
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetEnvVarsAsync(string serviceId, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(EnvVars[serviceId]));

    public Task SetEnvVarsAsync(string serviceId, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        Calls.Add($"set env {Services[serviceId].Name}");
        EnvVars[serviceId] = new Dictionary<string, string>(env);
        return Task.CompletedTask;
    }

    public Task<RenderDisk> AddDiskAsync(string serviceId, string name, string mountPath, int sizeGB, CancellationToken ct)
    {
        Calls.Add($"add disk {Services[serviceId].Name}");
        var disk = new RenderDisk(Id("dsk"), name, mountPath, sizeGB);
        Services[serviceId] = Services[serviceId] with { Disk = disk };
        return Task.FromResult(disk);
    }

    public Task UpdateDiskAsync(string diskId, string mountPath, int sizeGB, CancellationToken ct)
    {
        var (id, service) = Services.First(s => s.Value.Disk?.Id == diskId);
        Calls.Add($"update disk {service.Name}");
        Services[id] = service with { Disk = service.Disk! with { MountPath = mountPath, SizeGB = sizeGB } };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RenderCustomDomain>> ListCustomDomainsAsync(string serviceId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RenderCustomDomain>>([.. Domains[serviceId].Select(d => new RenderCustomDomain("cdm-" + d, d, "unverified"))]);

    public Task AddCustomDomainAsync(string serviceId, string name, CancellationToken ct)
    {
        Calls.Add($"add domain {name}");
        Domains[serviceId].Add(name);
        return Task.CompletedTask;
    }

    public Task<RenderDeploy> DeployAsync(string serviceId, string imageUrl, CancellationToken ct)
    {
        Calls.Add($"deploy {Services[serviceId].Name} {imageUrl}");
        Services[serviceId] = Services[serviceId] with { ImagePath = imageUrl };
        return Task.FromResult(StartDeploy(serviceId, imageUrl));
    }

    private RenderDeploy StartDeploy(string serviceId, string image, string trigger = "api")
    {
        var deploy = new RenderDeploy(Id("dep"), "build_in_progress", trigger, image);
        Deploys[deploy.Id] = (serviceId, image, deploy);
        return deploy;
    }

    /// <summary>Gives a deploy a status; one that goes live replaces the service's live one.</summary>
    private RenderDeploy SetStatus(string deployId, string status)
    {
        var entry = Deploys[deployId];
        if (status == "live")
        {
            foreach (var (id, other) in Deploys.Where(d => d.Value.ServiceId == entry.ServiceId && d.Value.Deploy.IsLive).ToList())
            {
                Deploys[id] = other with { Deploy = other.Deploy with { Status = "deactivated" } };
            }
        }

        var deploy = entry.Deploy with { Status = status };
        Deploys[deployId] = entry with { Deploy = deploy };
        return deploy;
    }

    /// <summary>Outcomes for particular deploys, ahead of <see cref="DeployOutcome"/>.</summary>
    public Dictionary<string, string> OutcomeOf { get; } = [];

    public Task<IReadOnlyList<RenderDeploy>> ListDeploysAsync(string serviceId, int limit, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<RenderDeploy>>([.. Deploys.Values.Where(d => d.ServiceId == serviceId)
            .Select(d => d.Deploy).Reverse().Take(limit)]);

    public Task<RenderDeploy> RollbackAsync(string serviceId, string deployId, CancellationToken ct)
    {
        // Like Render, leaves the service's settings alone.
        Calls.Add($"rollback {Services[serviceId].Name} to {deployId}");
        return Task.FromResult(StartDeploy(serviceId, Deploys[deployId].Image, "rollback"));
    }

    /// <summary>Marks a deploy as finished with <paramref name="status"/>.</summary>
    public void Finish(string deployId, string status = "live") => SetStatus(deployId, status);

    public Task<RenderDeploy?> GetDeployAsync(string serviceId, string deployId, CancellationToken ct)
    {
        if (!Deploys.TryGetValue(deployId, out var d))
        {
            return Task.FromResult<RenderDeploy?>(null);
        }

        // One poll in progress, then the outcome.
        if (d.Deploy.IsFinished)
        {
            return Task.FromResult<RenderDeploy?>(d.Deploy);
        }

        var next = d.Deploy.Status == "build_in_progress" ? "update_in_progress" : OutcomeOf.GetValueOrDefault(deployId, DeployOutcome);
        return Task.FromResult<RenderDeploy?>(SetStatus(deployId, next));
    }

    public Task<RenderDatastore?> FindPostgresAsync(string ownerId, string name, CancellationToken ct)
        => Task.FromResult(Datastores.Values.FirstOrDefault(d => d.Id.StartsWith("dpg", StringComparison.Ordinal) && d.Name == name));

    public Task<RenderDatastore?> GetPostgresAsync(string id, CancellationToken ct) => Task.FromResult(Poll(id));

    public Task<RenderDatastore> CreatePostgresAsync(JsonObject body, CancellationToken ct) => Task.FromResult(Create("dpg", body));

    public Task<RenderConnectionInfo> GetPostgresConnectionAsync(string id, CancellationToken ct)
        => Task.FromResult(new RenderConnectionInfo(
            $"postgresql://{Datastores[id].DatabaseName ?? "app"}_user:pg%2Fpass-{id}@{id}-a/{Datastores[id].DatabaseName ?? "app"}"));

    public Task DeletePostgresAsync(string id, CancellationToken ct)
    {
        Calls.Add($"delete postgres {Datastores[id].Name}");
        Datastores.Remove(id);
        return Task.CompletedTask;
    }

    public Task<RenderDatastore?> FindKeyValueAsync(string ownerId, string name, CancellationToken ct)
        => Task.FromResult(Datastores.Values.FirstOrDefault(d => d.Id.StartsWith("red", StringComparison.Ordinal) && d.Name == name));

    public Task<RenderDatastore?> GetKeyValueAsync(string id, CancellationToken ct) => Task.FromResult(Poll(id));

    public Task<RenderDatastore> CreateKeyValueAsync(JsonObject body, CancellationToken ct) => Task.FromResult(Create("red", body));

    public Task<RenderConnectionInfo> GetKeyValueConnectionAsync(string id, CancellationToken ct)
        => Task.FromResult(new RenderConnectionInfo($"redis://{id}:6379"));

    public Task DeleteKeyValueAsync(string id, CancellationToken ct)
    {
        Calls.Add($"delete key value {Datastores[id].Name}");
        Datastores.Remove(id);
        return Task.CompletedTask;
    }

    private RenderDatastore Create(string prefix, JsonObject body)
    {
        var name = body["name"]!.GetValue<string>();
        Calls.Add($"create {(prefix == "dpg" ? "postgres" : "key value")} {name}");
        var store = new RenderDatastore(Id(prefix), name, CreatingPolls > 0 ? "creating" : "available", body["plan"]!.GetValue<string>(),
            body["region"]!.GetValue<string>(), body["environmentId"]?.GetValue<string>(), body["version"]?.GetValue<string>(),
            body["databaseName"]?.GetValue<string>());
        Datastores[store.Id] = store;
        Bodies[store.Id] = body;
        if (store.EnvironmentId is { } e)
        {
            Link(e, store.Id);
        }

        return store;
    }

    private RenderDatastore? Poll(string id)
    {
        if (!Datastores.TryGetValue(id, out var store))
        {
            return null;
        }

        if (store.Status == "creating" && --CreatingPolls <= 0)
        {
            Datastores[id] = store = store with { Status = "available" };
        }

        return store;
    }

    public Task<RenderRegistryCredential?> FindRegistryCredentialAsync(string ownerId, string name, CancellationToken ct)
        => Task.FromResult(Credentials.Values.FirstOrDefault(c => c.Name == name));

    public Task<RenderRegistryCredential> SaveRegistryCredentialAsync(
        string? id, string ownerId, string name, string registry, string username, string token, CancellationToken ct)
    {
        Calls.Add($"{(id is null ? "create" : "update")} credential {name} {registry} {username}");
        var credential = new RenderRegistryCredential(id ?? Id("rgc"), name, registry, username);
        Credentials[credential.Id] = credential;
        return Task.FromResult(credential);
    }

    public Task<RenderLogPage> ListLogsAsync(RenderLogQuery query, CancellationToken ct)
    {
        LogQueries.Add(query);
        var matching = Logs
            .Where(l => query.StartTime is null || l.Timestamp >= query.StartTime)
            .Where(l => query.EndTime is null || l.Timestamp < query.EndTime)
            .ToList();
        var ordered = query.Backward ? matching.OrderByDescending(l => l.Timestamp).ToList() : matching.OrderBy(l => l.Timestamp).ToList();
        var page = ordered.Take(query.Limit).ToList();
        var more = ordered.Count > page.Count;
        return Task.FromResult(new RenderLogPage(page, more,
            more && !query.Backward ? page[^1].Timestamp.AddTicks(1) : null,
            more && query.Backward ? page[^1].Timestamp : null));
    }
}
