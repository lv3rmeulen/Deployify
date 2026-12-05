using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Render;

public enum RenderDatastoreKind
{
    /// <summary>Render Postgres.</summary>
    Postgres,

    /// <summary>Render Key Value (Redis-compatible).</summary>
    KeyValue
}

/// <summary>Where a Render database is reached on the private network, once it exists.</summary>
public sealed record RenderDbConnection(string Host, int Port, string? User, string? Password, string? Database)
{
    /// <summary>
    /// Reads an internal connection string: <c>postgresql://user:pass@dpg-…-a/db</c> or
    /// <c>redis://[user:pass@]red-…:6379</c>.
    /// </summary>
    public static RenderDbConnection Parse(string connectionString, RenderDatastoreKind kind)
    {
        if (!Uri.TryCreate(connectionString, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new InvalidOperationException("Render returned a connection string Deployify can't read.");
        }

        string? user = null, password = null;
        if (uri.UserInfo is { Length: > 0 } info)
        {
            var colon = info.IndexOf(':');
            user = Uri.UnescapeDataString(colon < 0 ? info : info[..colon]);
            password = colon < 0 ? null : Uri.UnescapeDataString(info[(colon + 1)..]);
        }

        var port = uri.IsDefaultPort || uri.Port <= 0 ? (kind == RenderDatastoreKind.Postgres ? 5432 : 6379) : uri.Port;
        var database = uri.AbsolutePath.Trim('/') is { Length: > 0 } db ? Uri.UnescapeDataString(db) : null;
        return new RenderDbConnection(uri.Host, port, string.IsNullOrEmpty(user) ? null : user, password, database);
    }
}

/// <summary>
/// A Postgres or Redis container from the manifest that becomes a Render Postgres database or a
/// Render Key Value instance instead of a running container. Services get its real connection
/// details as secret environment variables; until it exists they are placeholders.
/// </summary>
public sealed record RenderDatabase
{
    public required string Resource { get; init; }

    /// <summary>Its name on Render.</summary>
    public required string Name { get; init; }

    public required RenderDatastoreKind Kind { get; init; }

    public required string Plan { get; init; }

    /// <summary>Postgres major version.</summary>
    public string? Version { get; init; }

    public int? DiskSizeGB { get; init; }

    public bool HighAvailability { get; init; }

    public string? MaxmemoryPolicy { get; init; }

    /// <summary>The database the AppHost names with <c>AddDatabase</c>; Render Postgres holds one.</summary>
    public string? DatabaseName => Children.Values.FirstOrDefault();

    /// <summary>The child resources (<c>AddDatabase</c>) and the database each one names.</summary>
    public IReadOnlyDictionary<string, string> Children { get; init; } = new Dictionary<string, string>();

    public IReadOnlySet<string> PasswordParameters { get; init; } = new HashSet<string>();

    public IReadOnlySet<string> UserParameters { get; init; } = new HashSet<string>();

    /// <summary>The user name the container is set up with as plain text, which Aspire copies into connection properties.</summary>
    public string? LiteralUser { get; init; }

    /// <summary>How to reach it, once it exists and Deployify asked Render.</summary>
    public RenderDbConnection? Connection { get; init; }

    public bool IsPostgres => Kind == RenderDatastoreKind.Postgres;

    public string Description => IsPostgres
        ? $"Render Postgres {Version} ({Plan})"
        : $"Render Key Value ({Plan})";

    // A value made of parts, so the password stays secret in output and files.
    private ResolvedValue Host => ResolvedValue.Text(Connection?.Host ?? $"<{Name}.host>");

    private ResolvedValue Port => ResolvedValue.Text(Connection?.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                                     ?? (IsPostgres ? "5432" : "6379"));

    public ResolvedValue User => ResolvedValue.Text(Connection is null ? $"<{Name}.user>" : Connection.User ?? "");

    public ResolvedValue Password => ResolvedValue.Of(new ParameterPart(
        $"{Name}-password", "value", Connection is null ? $"<{Name}.password>" : Connection.Password ?? "", IsSecret: true));

    private static ResolvedValue Join(params object[] parts)
        => ResolvedValue.Concat(parts.Select(p => p as ResolvedValue ?? ResolvedValue.Text((string)p)));

    /// <summary>The connection string <c>{server.connectionString}</c> resolves to.</summary>
    public ResolvedValue ConnectionString => ConnectionStringFor(Connection?.Database ?? DatabaseName);

    public ResolvedValue ConnectionStringFor(string? database) => IsPostgres
        ? Join("Host=", Host, ";Port=", Port, ";Username=", User, ";Password=", Password,
            ";Database=", database ?? Connection?.Database ?? $"<{Name}.database>")
        : Connection is { Password: null }
            ? Join(Host, ":", Port)
            : Join(Host, ":", Port, ",password=", Password);

    /// <summary>A binding property of the server: <c>host</c>, <c>port</c>, <c>url</c>, <c>scheme</c>.</summary>
    public ResolvedValue Binding(string property) => property switch
    {
        "host" => Host,
        "port" or "targetPort" => Port,
        "scheme" => ResolvedValue.Text(IsPostgres ? "tcp" : "redis"),
        "url" => Join(IsPostgres ? "tcp://" : "redis://", Host, ":", Port),
        var other => throw new ExpressionException(ExpressionDiagnosticKind.UnsupportedProperty,
            $"Unknown binding property '{other}'. Supported: url, host, port, targetPort, scheme.")
    };

    /// <summary>The POST /postgres or POST /key-value body.</summary>
    public JsonObject CreateBody(string ownerId, string? environmentId, string region, IReadOnlyList<string> ipAllowList)
    {
        var body = new JsonObject { ["name"] = Name, ["ownerId"] = ownerId, ["plan"] = Plan, ["region"] = region };
        if (environmentId is not null)
        {
            body["environmentId"] = environmentId;
        }

        body["ipAllowList"] = new JsonArray([.. ipAllowList.Select(cidr => (JsonNode)new JsonObject
        {
            ["cidrBlock"] = cidr, ["description"] = "deployify"
        })]);

        if (IsPostgres)
        {
            body["version"] = Version;
            if (DatabaseName is { } db)
            {
                body["databaseName"] = db;
            }

            if (DiskSizeGB is { } size)
            {
                body["diskSizeGB"] = size;
            }

            if (HighAvailability)
            {
                body["enableHighAvailability"] = true;
            }
        }
        else if (MaxmemoryPolicy is { Length: > 0 } policy)
        {
            body["maxmemoryPolicy"] = policy;
        }

        return body;
    }
}

public static partial class RenderDatabases
{
    /// <summary>
    /// Finds the Postgres and Redis containers that become Render databases. Problems that stop
    /// a resource from being deployed the way it's configured go to <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<RenderDatabase> Find(AspireManifest manifest, RenderTargetConfig cfg, ICollection<string> problems)
    {
        var result = new List<RenderDatabase>();
        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable || resource.IsBuiltImage || resource.Image is null)
            {
                continue;
            }

            cfg.Databases.TryGetValue(name, out var settings);
            if (DetectKind(resource.Image) is not { } kind || settings?.Mode == RenderDatabaseMode.Container)
            {
                continue;
            }

            var children = ChildDatabases(name, manifest);
            var databases = children.Values.Distinct().ToList();
            if (kind == RenderDatastoreKind.Postgres && databases.Count > 1)
            {
                problems.Add($"{name}: a Render Postgres instance holds one database, but the app uses {string.Join(", ", databases)}. " +
                             $"Give each its own AddPostgres, or set Databases.{name}.Mode to \"Container\".");
            }

            var (passwords, users) = CredentialParameters(resource);
            var literalUser = resource.Env?.FirstOrDefault(e => e.Key.EndsWith("_USER", StringComparison.OrdinalIgnoreCase)).Value is { } u &&
                              !u.Contains('{')
                ? u
                : resource.ConnectionString is { } connection && LiteralUsername().Match(connection) is { Success: true } lu
                    ? lu.Groups["u"].Value
                    : null;

            result.Add(new RenderDatabase
            {
                Resource = name,
                Name = cfg.NameOf(name),
                Kind = kind,
                Plan = settings?.Plan ?? (kind == RenderDatastoreKind.Postgres ? "basic_256mb" : "starter"),
                Version = kind == RenderDatastoreKind.Postgres
                    ? settings?.Version ?? RenderNames.MajorVersion(resource.Image) ?? "17"
                    : null,
                DiskSizeGB = settings?.DiskSizeGB,
                HighAvailability = settings?.HighAvailability ?? false,
                MaxmemoryPolicy = settings?.MaxmemoryPolicy,
                Children = children,
                PasswordParameters = passwords,
                UserParameters = users,
                LiteralUser = literalUser
            });
        }

        return result;
    }

    /// <summary>Postgres for Postgres images, Key Value for Redis and Valkey images, otherwise null.</summary>
    public static RenderDatastoreKind? DetectKind(string image) => RenderNames.ShortName(image) switch
    {
        "postgres" or "postgis" or "pgvector" => RenderDatastoreKind.Postgres,
        "redis" or "valkey" or "redis-stack-server" => RenderDatastoreKind.KeyValue,
        _ => null
    };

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
    /// Reference handlers that point every reference to a Render database (its connection
    /// string, host and port, password parameter) at the database's real connection details.
    /// Everything else goes to the built-in handlers.
    /// </summary>
    public static IReadOnlyList<IReferenceHandler> Handlers(IReadOnlyList<RenderDatabase> databases)
    {
        var byResource = databases.ToDictionary(d => d.Resource, StringComparer.Ordinal);
        var children = databases
            .SelectMany(d => d.Children.Select(c => (Child: c.Key, Server: d, Database: c.Value)))
            .ToDictionary(c => c.Child, c => c.Server.ConnectionStringFor(c.Server.IsPostgres ? c.Database : null), StringComparer.Ordinal);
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
    /// <c>APPDB_URI</c>) that carry the container's user name as plain text. Values that hold a
    /// password are secrets, so both kinds are rewritten. Keys in <paramref name="skip"/> (set
    /// by serviceOverrides) are left alone.
    /// </summary>
    public static void RewriteConnectionProperties(
        ResolvedEnvironment env, IReadOnlyList<RenderDatabase> databases, IReadOnlySet<string> skip)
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
