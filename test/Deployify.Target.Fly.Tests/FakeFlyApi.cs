using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Deployify.Target.Fly.Tests;

/// <summary>
/// An in-memory Fly organization. Machines start and pass their checks, release commands exit
/// with 0 and clusters come up ready, unless told otherwise.
/// </summary>
internal sealed class FakeFlyApi : IFlyApi
{
    private int _next;

    public List<string> Calls { get; } = [];

    public string? PingError { get; set; }

    public Dictionary<string, FlyApp> Apps { get; } = new(StringComparer.Ordinal);

    /// <summary>App names taken in organizations the token can't see.</summary>
    public HashSet<string> TakenElsewhere { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<FlyMachine>> Machines { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, string>> Secrets { get; } = new(StringComparer.Ordinal);

    /// <summary>False: the token may set secrets but not read their values.</summary>
    public bool SecretsReadable { get; set; } = true;

    public Dictionary<string, ulong> SecretVersions { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<FlyVolume>> Volumes { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<FlyIp>> Ips { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<FlyCertificate>> Certificates { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, FlyPostgres> Postgres { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<string>> PostgresDatabases { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, List<string>> Attachments { get; } = new(StringComparer.Ordinal);

    /// <summary>The bodies of every Machine create and update, in order.</summary>
    public List<(string App, string? MachineId, JsonObject Body)> MachineBodies { get; } = [];

    /// <summary>Machines whose new config this returns true for stop with exit code 1 instead of passing.</summary>
    public Func<string, JsonObject, bool> Fails { get; set; } = (_, _) => false;

    /// <summary>The exit code release commands end with.</summary>
    public int ReleaseExitCode { get; set; }

    /// <summary>How many times a new cluster reads as "creating" before it is ready.</summary>
    public int CreatingPolls { get; set; }

    public List<FlyLogEntry> Logs { get; } = [];

    private string NewId(string prefix) => $"{prefix}{++_next:D4}";

    // ── Setup helpers ─────────────────────────────────────────────────────────

    public FlyApp AddApp(string name, string? owner = null)
    {
        var app = new FlyApp(NewId("app"), name, "deployed", "acme");
        Apps[name] = app;
        Machines[name] = [];
        Secrets[name] = owner is null ? [] : new Dictionary<string, string> { [FlyDiff.OwnerSecret] = owner };
        return app;
    }

    public List<FlyMachine> MachinesOf(string app) => Machines.GetValueOrDefault(app) ?? [];

    // ── IFlyApi ───────────────────────────────────────────────────────────────

    public Task<string?> PingAsync(string org, CancellationToken ct) => Task.FromResult(PingError);

    public Task<IReadOnlyList<FlyApp>> ListAppsAsync(string org, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyApp>>([.. Apps.Values.Where(a => a.OrgSlug == org)]);

    public Task<(FlyApp? App, bool Elsewhere)> FindAppAsync(string name, CancellationToken ct)
        => Task.FromResult((Apps.GetValueOrDefault(name), TakenElsewhere.Contains(name)));

    public Task<FlyApp> CreateAppAsync(string name, string org, CancellationToken ct)
    {
        Calls.Add($"create app {name}");
        var app = new FlyApp(NewId("app"), name, "pending", org);
        Apps[name] = app;
        Machines[name] = [];
        Secrets[name] = [];
        return Task.FromResult(app);
    }

    public Task DeleteAppAsync(string name, CancellationToken ct)
    {
        Calls.Add($"delete app {name}");
        Apps.Remove(name);
        Machines.Remove(name);
        Secrets.Remove(name);
        Volumes.Remove(name);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FlyMachine>> ListMachinesAsync(string app, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyMachine>>([.. MachinesOf(app)]);

    public Task<FlyMachine?> GetMachineAsync(string app, string id, CancellationToken ct)
        => Task.FromResult(MachinesOf(app).FirstOrDefault(m => m.Id == id));

    public Task<FlyMachine> CreateMachineAsync(string app, JsonObject body, CancellationToken ct)
    {
        var config = (JsonObject)body["config"]!.DeepClone();
        Calls.Add($"create machine {app} {(string?)body["region"]}{Role(config)}");
        MachineBodies.Add((app, null, (JsonObject)body.DeepClone()));
        var machine = Run(app, NewId("m"), (string)body["region"]!, config);
        Machines[app].Add(machine);
        Attach(app, machine);
        return Task.FromResult(machine);
    }

    public Task<FlyMachine> UpdateMachineAsync(string app, string id, JsonObject body, CancellationToken ct)
    {
        Calls.Add($"update machine {app} {id}");
        MachineBodies.Add((app, id, (JsonObject)body.DeepClone()));
        var list = Machines[app];
        var index = list.FindIndex(m => m.Id == id);
        if (index < 0)
        {
            throw new FlyApiException(HttpStatusCode.NotFound, $"machine {id} not found");
        }

        var machine = Run(app, id, list[index].Region, (JsonObject)body["config"]!.DeepClone());
        list[index] = machine;
        return Task.FromResult(machine);
    }

    public Task DestroyMachineAsync(string app, string id, CancellationToken ct)
    {
        Calls.Add($"destroy machine {app} {id}");
        if (Machines.TryGetValue(app, out var list))
        {
            list.RemoveAll(m => m.Id == id);
        }

        if (Volumes.TryGetValue(app, out var volumes))
        {
            for (var i = 0; i < volumes.Count; i++)
            {
                if (volumes[i].AttachedMachineId == id)
                {
                    volumes[i] = volumes[i] with { AttachedMachineId = null };
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FlyVolume>> ListVolumesAsync(string app, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyVolume>>([.. Volumes.GetValueOrDefault(app) ?? []]);

    public Task<FlyVolume> CreateVolumeAsync(string app, string name, string region, int sizeGB, CancellationToken ct)
    {
        Calls.Add($"create volume {app} {name} {region} {sizeGB}");
        var volume = new FlyVolume(NewId("vol_"), name, region, sizeGB, null, "created");
        (Volumes.TryGetValue(app, out var list) ? list : Volumes[app] = []).Add(volume);
        return Task.FromResult(volume);
    }

    public Task ExtendVolumeAsync(string app, string id, int sizeGB, CancellationToken ct)
    {
        Calls.Add($"extend volume {app} {id} {sizeGB}");
        var list = Volumes[app];
        var i = list.FindIndex(v => v.Id == id);
        list[i] = list[i] with { SizeGB = sizeGB };
        return Task.CompletedTask;
    }

    public Task<FlySecrets> ListSecretsAsync(string app, CancellationToken ct)
    {
        var secrets = Secrets.GetValueOrDefault(app) ?? [];
        return Task.FromResult(new FlySecrets(
            secrets.ToDictionary(s => s.Key, s => SecretsReadable ? s.Value : null, StringComparer.Ordinal), SecretsReadable));
    }

    public Task<ulong> UpdateSecretsAsync(string app, IReadOnlyDictionary<string, string?> values, CancellationToken ct)
    {
        Calls.Add($"set secrets {app} {string.Join(",", values.Keys.Order(StringComparer.Ordinal))}");
        var secrets = Secrets.TryGetValue(app, out var s) ? s : Secrets[app] = [];
        foreach (var (key, value) in values)
        {
            if (value is null)
            {
                secrets.Remove(key);
            }
            else
            {
                secrets[key] = value;
            }
        }

        var version = SecretVersions.GetValueOrDefault(app) + 1;
        SecretVersions[app] = version;
        return Task.FromResult(version);
    }

    public Task<IReadOnlyList<FlyIp>> ListIpsAsync(string app, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyIp>>([.. Ips.GetValueOrDefault(app) ?? []]);

    public Task AssignIpAsync(string app, string type, string org, CancellationToken ct)
    {
        Calls.Add($"assign ip {app} {type}");
        (Ips.TryGetValue(app, out var list) ? list : Ips[app] = []).Add(new FlyIp($"addr-{++_next}", type));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FlyCertificate>> ListCertificatesAsync(string app, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyCertificate>>([.. Certificates.GetValueOrDefault(app) ?? []]);

    public Task AddCertificateAsync(string app, string hostname, CancellationToken ct)
    {
        Calls.Add($"add certificate {app} {hostname}");
        (Certificates.TryGetValue(app, out var list) ? list : Certificates[app] = []).Add(new FlyCertificate(hostname, "pending"));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FlyPostgres>> ListPostgresAsync(string org, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FlyPostgres>>([.. Postgres.Values.Where(p => p.OrgSlug == org)
            .Select(p => p with { DirectHost = null, PoolerHost = null, AttachedApps = Attachments.GetValueOrDefault(p.Id) ?? [] })]);

    public Task<FlyPostgres?> GetPostgresAsync(string id, CancellationToken ct)
    {
        if (!Postgres.TryGetValue(id, out var cluster))
        {
            return Task.FromResult<FlyPostgres?>(null);
        }

        if (!cluster.IsReady && CreatingPolls-- <= 0)
        {
            cluster = Postgres[id] = cluster with { Status = "ready" };
        }

        return Task.FromResult<FlyPostgres?>(cluster with { AttachedApps = Attachments.GetValueOrDefault(id) ?? [] });
    }

    public Task<FlyPostgres> CreatePostgresAsync(JsonObject body, CancellationToken ct)
    {
        var name = (string)body["name"]!;
        Calls.Add($"create postgres {name} {(string?)body["plan"]} {(string?)body["region"]}");
        var id = NewId("pg");
        var cluster = new FlyPostgres
        {
            Id = id,
            Name = name,
            Status = "creating",
            Region = (string?)body["region"],
            Plan = (string?)body["plan"],
            PgMajorVersion = (string?)body["pg_major_version"],
            OrgSlug = (string?)body["org_slug"],
            DirectHost = $"direct.{id}.flympg.net",
            DirectPort = 5432,
            PoolerHost = $"pgbouncer.{id}.flympg.net",
            PoolerPort = 5432
        };
        Postgres[id] = cluster;
        PostgresDatabases[id] = [FlyDatabase.DefaultDatabase];
        return Task.FromResult(cluster);
    }

    public Task<IReadOnlyList<string>> ListPostgresDatabasesAsync(string id, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([.. PostgresDatabases[id]]);

    public Task CreatePostgresDatabaseAsync(string id, string name, CancellationToken ct)
    {
        Calls.Add($"create database {Postgres[id].Name} {name}");
        PostgresDatabases[id].Add(name);
        return Task.CompletedTask;
    }

    public Task<FlyCredentials> GetPostgresCredentialsAsync(string id, string username, CancellationToken ct)
        => Task.FromResult(new FlyCredentials(username, $"pw-{id}"));

    public Task AttachPostgresAsync(string id, string app, CancellationToken ct)
    {
        var list = Attachments.TryGetValue(id, out var a) ? a : Attachments[id] = [];
        if (!list.Contains(app))
        {
            list.Add(app);
        }

        return Task.CompletedTask;
    }

    public Task DeletePostgresAsync(string id, CancellationToken ct)
    {
        Calls.Add($"delete postgres {Postgres[id].Name}");
        Postgres.Remove(id);
        return Task.CompletedTask;
    }

    public Task<(IReadOnlyList<FlyLogEntry> Entries, string NextToken)> GetLogsAsync(string app, string nextToken, CancellationToken ct)
    {
        var from = nextToken.Length == 0 ? 0 : int.Parse(nextToken, System.Globalization.CultureInfo.InvariantCulture);
        var page = Logs.Skip(from).ToList();
        return Task.FromResult<(IReadOnlyList<FlyLogEntry>, string)>((page, (from + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    // ── Machines ──────────────────────────────────────────────────────────────

    private FlyMachine Run(string app, string id, string region, JsonObject config)
    {
        var release = (string?)config["metadata"]?[DesiredApp.RoleKey] == "release";
        var fails = !release && Fails(app, config);
        var checks = config["checks"] is JsonObject c
            ? c.Select(kv => new FlyCheckStatus(kv.Key, fails ? "critical" : "passing", fails ? "500 Internal Server Error" : null)).ToList()
            : [];
        return new FlyMachine
        {
            Id = id,
            Region = region,
            InstanceId = NewId("inst"),
            Config = config,
            State = release ? "stopped" : fails ? "stopped" : "started",
            LastExitCode = release ? ReleaseExitCode : fails ? 1 : null,
            Checks = checks
        };
    }

    private void Attach(string app, FlyMachine machine)
    {
        if (machine.MountedVolume is not { } volumeId || !Volumes.TryGetValue(app, out var volumes))
        {
            return;
        }

        var i = volumes.FindIndex(v => v.Id == volumeId);
        if (i >= 0)
        {
            volumes[i] = volumes[i] with { AttachedMachineId = machine.Id };
        }
    }

    private static string Role(JsonObject config)
        => (string?)config["metadata"]?[DesiredApp.RoleKey] is { } role ? $" ({role})" : "";
}
