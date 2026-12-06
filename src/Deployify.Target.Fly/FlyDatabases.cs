using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Fly;

/// <summary>Where a Managed Postgres cluster is reached on the organization's private network, once it exists.</summary>
public sealed record FlyDbConnection(string Host, int Port, string User, string Password);

/// <summary>
/// A Postgres container from the manifest that becomes a Fly Managed Postgres cluster instead of
/// a running container. Apps get its real connection details as secrets; until it exists they are
/// placeholders.
/// </summary>
public sealed record FlyDatabase
{
    /// <summary>The database every cluster has, used when the AppHost names none.</summary>
    public const string DefaultDatabase = "fly-db";

    /// <summary>The user every cluster has. Deployify connects as it.</summary>
    public const string DefaultUser = "fly-user";

    public required string Resource { get; init; }

    /// <summary>The cluster's name.</summary>
    public required string Name { get; init; }

    public required string Plan { get; init; }

    public required string Region { get; init; }

    /// <summary>Postgres major version, or null for Fly's default.</summary>
    public string? Version { get; init; }

    public int? DiskSizeGB { get; init; }

    public bool PostGIS { get; init; }

    public bool UsePooler { get; init; }

    /// <summary>The child resources (<c>AddDatabase</c>) and the database each one names.</summary>
    public IReadOnlyDictionary<string, string> Children { get; init; } = new Dictionary<string, string>();

    /// <summary>The databases the cluster must have: the children's, or the default one.</summary>
    public IReadOnlyList<string> DatabaseNames
        => Children.Count == 0 ? [DefaultDatabase] : [.. Children.Values.Distinct(StringComparer.Ordinal)];

    public IReadOnlySet<string> PasswordParameters { get; init; } = new HashSet<string>();

    public IReadOnlySet<string> UserParameters { get; init; } = new HashSet<string>();

    /// <summary>The user name the container is set up with as plain text, which Aspire copies into connection properties.</summary>
    public string? LiteralUser { get; init; }

    /// <summary>How to reach it, once it exists and Deployify asked Fly.</summary>
    public FlyDbConnection? Connection { get; init; }

    public string Description => $"Managed Postgres{(Version is null ? "" : " " + Version)} ({Plan}, {Region})";

    private ResolvedValue Host => ResolvedValue.Text(Connection?.Host ?? $"<{Name}.host>");

    private ResolvedValue Port => ResolvedValue.Text(Connection?.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "5432");

    public ResolvedValue User => ResolvedValue.Text(Connection?.User ?? $"<{Name}.user>");

    // A value made of parts, so the password stays secret in output and files.
    public ResolvedValue Password => ResolvedValue.Of(new ParameterPart(
        $"{Name}-password", "value", Connection?.Password ?? $"<{Name}.password>", IsSecret: true));

    private static ResolvedValue Join(params object[] parts)
        => ResolvedValue.Concat(parts.Select(p => p as ResolvedValue ?? ResolvedValue.Text((string)p)));

    /// <summary>The connection string <c>{server.connectionString}</c> resolves to.</summary>
    public ResolvedValue ConnectionString => ConnectionStringFor(Children.Values.FirstOrDefault() ?? DefaultDatabase);

    public ResolvedValue ConnectionStringFor(string database)
        => Join("Host=", Host, ";Port=", Port, ";Username=", User, ";Password=", Password, ";Database=", database);

    /// <summary>A binding property of the server: <c>host</c>, <c>port</c>, <c>url</c>, <c>scheme</c>.</summary>
    public ResolvedValue Binding(string property) => property switch
    {
        "host" => Host,
        "port" or "targetPort" => Port,
        "scheme" => ResolvedValue.Text("tcp"),
        "url" => Join("tcp://", Host, ":", Port),
        var other => throw new ExpressionException(ExpressionDiagnosticKind.UnsupportedProperty,
            $"Unknown binding property '{other}'. Supported: url, host, port, targetPort, scheme.")
    };

    /// <summary>The POST /postgres body.</summary>
    public JsonObject CreateBody(string org)
    {
        var body = new JsonObject { ["org_slug"] = org, ["name"] = Name, ["region"] = Region, ["plan"] = Plan, ["postgis_enabled"] = PostGIS };
        if (Version is not null)
        {
            body["pg_major_version"] = Version;
        }

        if (DiskSizeGB is { } size)
        {
            body["disk_size_gb"] = size;
        }

        return body;
    }

    /// <summary>Where the apps connect: the primary, or its pooler with <see cref="UsePooler"/>.</summary>
    public (string? Host, int Port) Endpoint(FlyPostgres cluster)
        => UsePooler && cluster.PoolerHost is not null ? (cluster.PoolerHost, cluster.PoolerPort) : (cluster.DirectHost, cluster.DirectPort);
}

public static partial class FlyDatabases
{
    /// <summary>The Managed Postgres plans Fly offers, cheapest first.</summary>
    public static readonly IReadOnlyList<string> Plans = ["dev-256", "basic", "starter", "launch", "scale"];

    /// <summary>
    /// Finds the Postgres containers that become Managed Postgres clusters. Problems that stop a
    /// resource from being deployed the way it's configured go to <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<FlyDatabase> Find(AspireManifest manifest, FlyTargetConfig cfg, ICollection<string> problems)
    {
        var result = new List<FlyDatabase>();
        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable || resource.IsBuiltImage || resource.Image is null)
            {
                continue;
            }

            cfg.Databases.TryGetValue(name, out var settings);
            if (!IsPostgres(resource.Image) || settings?.Mode == FlyDatabaseMode.Container)
            {
                continue;
            }

            var plan = settings?.Plan ?? "basic";
            if (!Plans.Contains(plan))
            {
                problems.Add($"{name}: '{plan}' isn't a Managed Postgres plan; use {string.Join(", ", Plans)}.");
            }

            var (passwords, users) = CredentialParameters(resource);
            var literalUser = resource.Env?.FirstOrDefault(e => e.Key.EndsWith("_USER", StringComparison.OrdinalIgnoreCase)).Value is { } u &&
                              !u.Contains('{')
                ? u
                : resource.ConnectionString is { } connection && LiteralUsername().Match(connection) is { Success: true } lu
                    ? lu.Groups["u"].Value
                    : null;

            result.Add(new FlyDatabase
            {
                Resource = name,
                Name = cfg.NameOf(name),
                Plan = plan,
                Region = settings?.Region ?? cfg.PrimaryRegion,
                Version = settings?.Version ?? FlyNames.MajorVersion(resource.Image),
                DiskSizeGB = settings?.DiskSizeGB,
                PostGIS = FlyNames.ShortName(resource.Image) == "postgis",
                UsePooler = settings?.UsePooler ?? false,
                Children = ChildDatabases(name, manifest),
                PasswordParameters = passwords,
                UserParameters = users,
                LiteralUser = literalUser
            });
        }

        return result;
    }

    public static bool IsPostgres(string image) => FlyNames.ShortName(image) is "postgres" or "postgis" or "pgvector";

    /// <summary>
    /// The database names of <c>AddDatabase</c> children: their <c>databaseName</c>, their
    /// <c>Database=</c> value, or their resource name.
    /// </summary>
    private static Dictionary<string, string> ChildDatabases(string server, AspireManifest manifest)
    {
        var children = new Dictionary<string, string>(StringComparer.Ordinal);
        var serverReference = "{" + server + ".connectionString}";
        foreach (var (name, resource) in manifest.Resources)
        {
            var isChild = name != server &&
                          (resource.Parent == server ||
                           resource.ConnectionString?.StartsWith(serverReference, StringComparison.Ordinal) == true);
            if (!isChild)
            {
                continue;
            }

            var clause = resource.ConnectionString is { } cs ? DatabaseClause().Match(cs) : null;
            var database =
                resource.ExtensionData is not null &&
                resource.ExtensionData.TryGetValue("databaseName", out var dn) && dn.ValueKind == JsonValueKind.String
                    ? dn.GetString()
                    : clause is { Success: true }
                        ? clause.Groups["db"].Value.Trim()
                        : resource.Type.EndsWith(".database.v0", StringComparison.Ordinal) ? name : null;
            if (!string.IsNullOrEmpty(database))
            {
                children[name] = database;
            }
        }

        return children;
    }

    /// <summary>The parameters that carry the server's password and user name, in its env, connection string or args.</summary>
    private static (HashSet<string> Passwords, HashSet<string> Users) CredentialParameters(AspireResource resource)
    {
        var passwords = new HashSet<string>(StringComparer.Ordinal);
        var users = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, value) in resource.Env ?? [])
        {
            var target = key.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ? passwords
                : key.Contains("USER", StringComparison.OrdinalIgnoreCase) ? users
                : null;
            if (target is not null)
            {
                foreach (Match m in ParameterValue().Matches(value))
                {
                    target.Add(m.Groups["p"].Value);
                }
            }
        }

        if (resource.ConnectionString is { } cs)
        {
            foreach (Match m in CredentialClause().Matches(cs))
            {
                (m.Groups["k"].Value.StartsWith("pass", StringComparison.OrdinalIgnoreCase) ? passwords : users).Add(m.Groups["p"].Value);
            }
        }

        return (passwords, users);
    }

    /// <summary>
    /// Reference handlers that point every reference to a Managed Postgres cluster (its connection
    /// string, host and port, password parameter) at the cluster's real connection details.
    /// Everything else goes to the built-in handlers.
    /// </summary>
    public static IReadOnlyList<IReferenceHandler> Handlers(IReadOnlyList<FlyDatabase> databases)
    {
        var byResource = databases.ToDictionary(d => d.Resource, StringComparer.Ordinal);
        var children = databases
            .SelectMany(d => d.Children.Select(c => (Child: c.Key, Server: d, Database: c.Value)))
            .ToDictionary(c => c.Child, c => c.Server.ConnectionStringFor(c.Database), StringComparer.Ordinal);
        var credentials = new Dictionary<string, ResolvedValue>(StringComparer.Ordinal);
        foreach (var db in databases)
        {
            foreach (var p in db.UserParameters)
            {
                credentials[p] = db.User;
            }

            foreach (var p in db.PasswordParameters)
            {
                credentials[p] = db.Password;
            }
        }

        return
        [
            new Override(new ConnectionStringHandler(), ctx =>
                byResource.TryGetValue(ctx.ResourceName, out var db) ? db.ConnectionString : children.GetValueOrDefault(ctx.ResourceName)),
            new Override(new BindingsHandler(), ctx =>
            {
                if (!byResource.TryGetValue(ctx.ResourceName, out var db))
                {
                    return null;
                }

                ctx.RequireArguments(2, "bindings.<binding>.<url|host|port|targetPort|scheme>");
                return db.Binding(ctx.Arguments[1]);
            }),
            new Override(new ValueHandler(), ctx => credentials.GetValueOrDefault(ctx.ResourceName)),
            new Override(new InputsHandler(), ctx => credentials.GetValueOrDefault(ctx.ResourceName))
        ];
    }

    /// <summary>
    /// Fixes the connection properties Aspire adds for each reference (<c>APPDB_USERNAME</c>,
    /// <c>APPDB_URI</c>) that carry the container's user name as plain text. Keys in
    /// <paramref name="skip"/> (set by serviceOverrides) are left alone.
    /// </summary>
    public static void RewriteConnectionProperties(
        ResolvedEnvironment env, IReadOnlyList<FlyDatabase> databases, IReadOnlySet<string> skip)
    {
        foreach (var db in databases.Where(d => d.LiteralUser is not null))
        {
            var user = db.User.ToString();
            var prefixes = db.Children.Keys.Append(db.Resource).Select(EnvPrefix).ToList();
            string Rewrite(string key, string text)
            {
                var prefix = prefixes.FirstOrDefault(p => key.StartsWith(p + "_", StringComparison.OrdinalIgnoreCase));
                return prefix is null
                    ? text
                    : key[(prefix.Length + 1)..].ToUpperInvariant() switch
                    {
                        "USERNAME" or "USER" when text == db.LiteralUser => user,
                        "URI" => text.Replace($"://{db.LiteralUser}:", $"://{Uri.EscapeDataString(user)}:", StringComparison.Ordinal),
                        _ => text
                    };
            }

            foreach (var key in env.Plain.Keys.Where(k => !skip.Contains(k)).ToList())
            {
                env.Plain[key] = Rewrite(key, env.Plain[key]);
            }

            foreach (var key in env.Secrets.Keys.Where(k => !skip.Contains(k)).ToList())
            {
                env.Secrets[key] = ResolvedValue.Concat(env.Secrets[key].Parts.Select(part =>
                    part is TextPart text ? ResolvedValue.Text(Rewrite(key, text.Text)) : ResolvedValue.Of(part)));
            }
        }
    }

    private static string EnvPrefix(string resource)
        => new([.. resource.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

    /// <summary>Answers a reference itself when <c>replacement</c> returns a value; otherwise asks <c>inner</c>.</summary>
    private sealed class Override(IReferenceHandler inner, Func<ReferenceContext, ResolvedValue?> replacement) : IReferenceHandler
    {
        public string Property => inner.Property;

        public ValueTask<ResolvedValue> ResolveAsync(ReferenceContext context)
            => replacement(context) is { } value ? ValueTask.FromResult(value) : inner.ResolveAsync(context);
    }

    [GeneratedRegex(@"\{(?<p>[A-Za-z0-9_-]+)\.(value|inputs\.value)\}")]
    private static partial Regex ParameterValue();

    [GeneratedRegex(@"(?<k>password|pwd|username|user id|userid|user)\s*=\s*\{(?<p>[A-Za-z0-9_-]+)\.(value|inputs\.value)\}",
        RegexOptions.IgnoreCase)]
    private static partial Regex CredentialClause();

    [GeneratedRegex(@"(?:^|;)\s*(?:Username|User Id|UserId|User)\s*=\s*(?<u>[^;{}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LiteralUsername();

    [GeneratedRegex(@"(?:^|;)\s*Database\s*=\s*(?<db>[^;{}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseClause();
}
