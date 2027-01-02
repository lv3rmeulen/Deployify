using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Railway;

/// <summary>
/// A Postgres or Redis container from the manifest that becomes a Railway database: a service
/// made from Railway's template, with a volume and generated credentials. Services reach it
/// through Railway reference variables (<c>${{pg.PGPASSWORD}}</c>), which Railway fills in.
/// </summary>
public sealed record RailwayDatabase
{
    /// <summary>The Aspire resource name, which is also the Railway service name.</summary>
    public required string Resource { get; init; }

    /// <summary><c>postgres</c>, <c>mysql</c>, <c>redis</c> or <c>mongo</c>, as Railway's change sets name engines.</summary>
    public required string Engine { get; init; }

    public required string Image { get; init; }

    /// <summary>The child resources (<c>AddDatabase</c>) and the database each one names.</summary>
    public IReadOnlyDictionary<string, string> Children { get; init; } = new Dictionary<string, string>();

    /// <summary>Parameters that hold this server's password in the manifest; they resolve to Railway's password.</summary>
    public IReadOnlySet<string> PasswordParameters { get; init; } = new HashSet<string>();

    /// <summary>Parameters that hold this server's user name.</summary>
    public IReadOnlySet<string> UserParameters { get; init; } = new HashSet<string>();

    /// <summary>The user name the container is set up with as plain text (<c>postgres</c>), or null.</summary>
    public string? LiteralUser { get; init; }

    public bool IsPostgres => Engine == "postgres";

    /// <summary>True for engines whose Railway template holds one database (Postgres and MySQL, named <c>railway</c>).</summary>
    public bool HasOneDatabase => Engine is "postgres" or "mysql";

    /// <summary>The engine's name for people.</summary>
    public string Display => Engine switch { "postgres" => "Postgres", "mysql" => "MySQL", "mongo" => "MongoDB", _ => "Redis" };

    /// <summary>The variable Railway's template exposes the connection URL as.</summary>
    public string Output => Engine switch { "postgres" => "DATABASE_URL", "mysql" => "MYSQL_URL", "mongo" => "MONGO_URL", _ => "REDIS_URL" };

    public string Port => Engine switch { "postgres" => "5432", "mysql" => "3306", "mongo" => "27017", _ => "6379" };

    /// <summary>A Railway reference to one of this database's variables.</summary>
    public string Variable(string name) => "${{" + Resource + "." + name + "}}";

    public string Host => IsPostgres ? Variable("PGHOST") : Variable("RAILWAY_PRIVATE_DOMAIN");

    public string Password => Engine switch
    {
        "postgres" => Variable("PGPASSWORD"),
        "mysql" => Variable("MYSQLPASSWORD"),
        "mongo" => Variable("MONGOPASSWORD"),
        _ => Variable("REDISPASSWORD")
    };

    public string User => Engine switch
    {
        "postgres" => Variable("PGUSER"),
        "mysql" => Variable("MYSQLUSER"),
        "mongo" => Variable("MONGOUSER"),
        _ => "default"
    };

    /// <summary>The connection string <c>{server.connectionString}</c> resolves to, in the format Aspire's client integration reads.</summary>
    public string ConnectionString => Engine switch
    {
        "postgres" => $"Host={Host};Port={Port};Username={User};Password={Password}",
        "mysql" => $"Server={Host};Port={Port};User ID={User};Password={Password}",
        "mongo" => $"mongodb://{User}:{Password}@{Host}:{Port}?authSource=admin",
        _ => $"{Host}:{Port},password={Password}"
    };

    /// <summary>
    /// The connection string of a child database (<c>AddDatabase</c>). Railway's Postgres and
    /// MySQL hold one database, named in <c>PGDATABASE</c> and <c>MYSQLDATABASE</c>; MongoDB
    /// creates a database when it's first written to, so it keeps the child's own name.
    /// </summary>
    public string ChildConnectionString(string database) => Engine switch
    {
        "postgres" => $"{ConnectionString};Database={Variable("PGDATABASE")}",
        "mysql" => $"{ConnectionString};Database={Variable("MYSQLDATABASE")}",
        "mongo" => $"mongodb://{User}:{Password}@{Host}:{Port}/{database}?authSource=admin",
        _ => ConnectionString
    };
}

public static partial class RailwayDatabases
{
    /// <summary>Railway's Postgres image, which the dashboard's Postgres template runs.</summary>
    public const string PostgresImage = "ghcr.io/railwayapp-templates/postgres-ssl";

    /// <summary>Railway's Redis image, which the dashboard's Redis template runs.</summary>
    public const string RedisImage = "railwayapp/redis:8.2";

    private static readonly HashSet<string> s_postgresMajors = ["13", "14", "15", "16", "17", "18"];

    /// <summary>
    /// Finds the Postgres and Redis containers that become Railway databases. Problems that stop a
    /// resource from being deployed the way it's configured go to <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<RailwayDatabase> Find(
        AspireManifest manifest, RailwayTargetConfig cfg, ICollection<string> problems, ICollection<string> warnings)
    {
        var result = new List<RailwayDatabase>();
        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable || resource.IsBuiltImage || resource.Image is null)
            {
                continue;
            }

            cfg.Databases.TryGetValue(name, out var settings);
            var engine = DetectEngine(resource.Image);
            if (engine is null || settings?.Mode == RailwayDatabaseMode.Container)
            {
                continue;
            }

            var children = ChildDatabases(name, manifest);
            var databases = children.Values.Distinct().ToList();
            var display = engine == "postgres" ? "Postgres" : "MySQL";
            if (engine is "postgres" or "mysql" && databases.Count > 1)
            {
                problems.Add($"{name}: Railway's {display} holds one database, but the app uses {string.Join(", ", databases)}. " +
                             $"Use one database, or set Databases.{name}.Mode to \"Container\" to run the container instead " +
                             "(not for a database that is already deployed: its data doesn't move along).");
            }
            else if (engine is "postgres" or "mysql" && databases.Count == 1 && databases[0] != "railway")
            {
                warnings.Add($"{name}: the app's database '{databases[0]}' is Railway's {display} database, which is named 'railway'.");
            }

            var image = settings?.Image is { Length: > 0 } configured
                ? configured
                : engine switch
                {
                    "postgres" => $"{PostgresImage}:{(MajorVersion(resource.Image) is { } major && s_postgresMajors.Contains(major) ? major : "17")}",
                    "redis" => RedisImage,
                    _ => resource.Image
                };

            var (passwords, users) = CredentialParameters(resource);
            var literalUser = resource.Env?.FirstOrDefault(e => e.Key.EndsWith("_USER", StringComparison.OrdinalIgnoreCase)).Value is { } u &&
                              !u.Contains('{')
                ? u
                : resource.ConnectionString is { } connection && LiteralUsername().Match(connection) is { Success: true } lu
                    ? lu.Groups["u"].Value
                    : null;

            result.Add(new RailwayDatabase
            {
                Resource = name,
                Engine = engine,
                Image = image,
                Children = children,
                PasswordParameters = passwords,
                UserParameters = users,
                LiteralUser = literalUser
            });
        }

        return result;
    }

    /// <summary>The Railway database engine an image becomes, or null for an image that stays a service.</summary>
    public static string? DetectEngine(string image) => ShortName(image) switch
    {
        "postgres" or "postgis" or "pgvector" or "postgres-ssl" => "postgres",
        "mysql" => "mysql",
        "mongo" or "mongodb" => "mongo",
        "redis" or "valkey" or "redis-stack-server" => "redis",
        _ => null
    };

    /// <summary>The repository name without registry or namespace: <c>postgres</c> for <c>docker.io/library/postgres:17</c>.</summary>
    public static string ShortName(string image)
    {
        var (name, _) = Split(image);
        return name[(name.LastIndexOf('/') + 1)..].ToLowerInvariant();
    }

    /// <summary>The leading number of the tag (<c>17</c> for <c>postgres:17.6-alpine</c>), or null.</summary>
    public static string? MajorVersion(string image)
    {
        var (_, tag) = Split(image);
        if (tag is null)
        {
            return null;
        }

        var end = 0;
        while (end < tag.Length && char.IsAsciiDigit(tag[end]))
        {
            end++;
        }

        return end == 0 ? null : tag[..end];
    }

    /// <summary>Splits <c>name[:tag][@digest]</c> into the name and the tag. A ':' before the last '/' is a registry port.</summary>
    private static (string Name, string? Tag) Split(string image)
    {
        var at = image.IndexOf('@');
        if (at >= 0)
        {
            image = image[..at];
        }

        var colon = image.LastIndexOf(':');
        return colon > image.LastIndexOf('/') ? (image[..colon], image[(colon + 1)..]) : (image, null);
    }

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
            var cs = resource.ConnectionString;
            var isChild = name != server &&
                          (resource.Parent == server ||
                           cs?.StartsWith(serverReference, StringComparison.Ordinal) == true ||
                           // Aspire writes a MongoDB database as a URL of its own, built from the server's bindings.
                           (resource.Type.StartsWith("value.", StringComparison.Ordinal) &&
                            cs?.Contains("{" + server + ".bindings.", StringComparison.Ordinal) == true));
            if (!isChild)
            {
                continue;
            }

            var clause = cs is null ? null : DatabaseClause().Match(cs) is { Success: true } c ? c : MongoPath().Match(cs);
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

        if (resource.ExtensionData is not null && resource.ExtensionData.TryGetValue("args", out var args) &&
            args.ValueKind == JsonValueKind.Array)
        {
            var previous = "";
            foreach (var arg in args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!))
            {
                if (previous.Contains("pass", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (Match m in ParameterValue().Matches(arg))
                    {
                        passwords.Add(m.Groups["p"].Value);
                    }
                }

                previous = arg;
            }
        }

        return (passwords, users);
    }

    /// <summary>
    /// Reference handlers that point every reference to a Railway database (its connection string,
    /// its host and port, its password parameter) at Railway reference variables. Everything else
    /// goes to the built-in handlers.
    /// </summary>
    public static IReadOnlyList<IReferenceHandler> Handlers(IReadOnlyList<RailwayDatabase> databases)
    {
        var byResource = databases.ToDictionary(d => d.Resource, StringComparer.Ordinal);
        var children = databases
            .SelectMany(d => d.Children.Select(child => (Child: child.Key, Connection: d.ChildConnectionString(child.Value))))
            .ToDictionary(c => c.Child, c => c.Connection, StringComparer.Ordinal);
        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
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
                byResource.TryGetValue(ctx.ResourceName, out var db) ? BindingProperty(db, ctx) : null),
            new Override(new ValueHandler(), ctx => credentials.GetValueOrDefault(ctx.ResourceName), isReference: true),
            new Override(new InputsHandler(), ctx => credentials.GetValueOrDefault(ctx.ResourceName), isReference: true)
        ];
    }

    private static string BindingProperty(RailwayDatabase db, ReferenceContext context)
    {
        context.RequireArguments(2, "bindings.<binding>.<url|host|port|targetPort|scheme>");
        var scheme = db.Engine switch { "redis" => "redis", "mongo" => "mongodb", _ => "tcp" };
        return context.Arguments[1] switch
        {
            "host" => db.Host,
            "port" or "targetPort" => db.Port,
            "scheme" => scheme,
            "url" => $"{scheme}://{db.Host}:{db.Port}",
            var other => throw new ExpressionException(ExpressionDiagnosticKind.UnsupportedProperty,
                $"Unknown binding property '{other}'. Supported: url, host, port, targetPort, scheme.")
        };
    }

    /// <summary>
    /// Fixes the connection properties Aspire adds for each reference (<c>APPDB_USERNAME</c>,
    /// <c>APPDB_URI</c>) that carry the container's user name as plain text. Returns the changed keys.
    /// </summary>
    public static IReadOnlyList<string> RewriteConnectionProperties(
        IDictionary<string, string> env, IReadOnlyList<RailwayDatabase> databases)
    {
        var changed = new List<string>();
        foreach (var db in databases.Where(d => d.LiteralUser is not null && d.Engine is "postgres" or "mysql" or "mongo"))
        {
            var prefixes = db.Children.Keys.Append(db.Resource).Select(EnvPrefix).ToList();
            foreach (var key in env.Keys.ToList())
            {
                var prefix = prefixes.FirstOrDefault(p => key.StartsWith(p + "_", StringComparison.OrdinalIgnoreCase));
                if (prefix is null)
                {
                    continue;
                }

                var suffix = key[(prefix.Length + 1)..].ToUpperInvariant();
                var value = env[key];
                var rewritten = suffix switch
                {
                    "USERNAME" or "USER" when value == db.LiteralUser => db.User,
                    "URI" or "URL" => value.Replace($"://{db.LiteralUser}:", $"://{db.User}:", StringComparison.Ordinal),
                    _ => value
                };
                if (rewritten != value)
                {
                    env[key] = rewritten;
                    changed.Add(key);
                }
            }
        }

        return changed;
    }

    /// <summary>The environment variable prefix Aspire uses for a reference: <c>my-db</c> becomes <c>MY_DB</c>.</summary>
    private static string EnvPrefix(string resource)
        => new([.. resource.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);

    /// <summary>
    /// Answers a reference itself when <c>replacement</c> returns text; otherwise asks <c>inner</c>. With
    /// <c>isReference</c>, that text is one variable that the platform fills in.
    /// </summary>
    private sealed class Override(IReferenceHandler inner, Func<ReferenceContext, string?> replacement, bool isReference = false) : IReferenceHandler
    {
        public string Property => inner.Property;

        public ValueTask<ResolvedValue> ResolveAsync(ReferenceContext context)
            => replacement(context) is { } text
                ? ValueTask.FromResult(isReference ? ResolvedValue.Of(new PlatformReferencePart(text)) : ResolvedValue.Text(text))
                : inner.ResolveAsync(context);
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

    /// <summary>The database in a MongoDB URL: <c>…:{port}/events?authSource=admin</c>.</summary>
    [GeneratedRegex(@"\}/(?<db>[A-Za-z0-9_.-]+)(?:\?|$)")]
    private static partial Regex MongoPath();
}
