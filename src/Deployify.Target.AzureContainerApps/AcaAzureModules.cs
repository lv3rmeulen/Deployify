using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.AzureContainerApps;

/// <summary>One Azure resource of the AppHost: a Bicep module, which Aspire writes next to the manifest.</summary>
internal sealed record AcaAzureModule(string Name, AspireResource Resource, JsonObject Parameters, IReadOnlySet<string> Needs)
{
    /// <summary>The resource group the AppHost names for a resource that exists already (<c>PublishAsExisting</c>).</summary>
    public string? ResourceGroup { get; init; }

    public string? Subscription { get; init; }

    /// <summary>
    /// Whether it gives roles to an identity it leaves to the deployer: <c>"principalId": ""</c>, as Aspire writes it
    /// without an Azure environment in the AppHost.
    /// </summary>
    public bool WantsIdentity => Blank("principalId");

    public bool Blank(string parameter) => Parameters[parameter] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.ToString().Length == 0;
}

/// <summary>A user-assigned managed identity.</summary>
internal sealed record AcaManagedIdentity(string Id, string ClientId, string PrincipalId, string Name);

/// <summary>A deployment in a resource group's history: <paramref name="Name"/> says of which module, and with what.</summary>
internal sealed record AcaModuleDeployment(string Name, string State, string Time, IReadOnlyDictionary<string, string>? Outputs)
{
    public bool Succeeded => string.Equals(State, "Succeeded", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The AppHost's Azure resources, and how they hang together.</summary>
internal static partial class AcaAzureModules
{
    /// <summary>
    /// The modules to deploy, each after the ones it needs. Left out: those in <c>ignoreResources</c> with the ones that
    /// only make sense with them (their role assignments), and a Container Apps environment of the AppHost's own with
    /// what only that uses, since the apps run in <c>aca.environmentName</c>.
    /// </summary>
    public static IReadOnlyList<AcaAzureModule> Read(AspireManifest manifest, IReadOnlyCollection<string> ignore)
        => ReadAll(manifest, ignore).Modules;

    /// <summary>The network that the AppHost gives its Container Apps environment, or null.</summary>
    public static AcaAppHostNetwork? Network(AspireManifest manifest, IReadOnlyCollection<string> ignore)
        => ReadAll(manifest, ignore).Network;

    private static (IReadOnlyList<AcaAzureModule> Modules, AcaAppHostNetwork? Network) ReadAll(AspireManifest manifest, IReadOnlyCollection<string> ignore)
    {
        var modules = new Dictionary<string, AcaAzureModule>(StringComparer.Ordinal);
        foreach (var (name, resource) in manifest.Resources.Where(r => ResourceTypes.IsAzureModule(r.Value.Type)))
        {
            var parameters = Object(resource, "params");
            var scope = Object(resource, "scope");
            modules[name] = new AcaAzureModule(name, resource, parameters, References(manifest, parameters.ToJsonString()))
            {
                ResourceGroup = scope["resourceGroup"]?.ToString(), Subscription = scope["subscription"]?.ToString()
            };
        }

        Drop(modules, ignore.Where(modules.ContainsKey), dependents: true);

        var network = NetworkOf(modules);

        // The AppHost's own compute environment: the apps' generated deployments name it by these outputs.
        var deployments = manifest.Resources.Values.Select(Deployment).Where(d => d.Length > 0).ToList();
        var compute = deployments.SelectMany(d => ComputeOutput().Matches(d).Select(m => m.Groups["res"].Value)).Where(modules.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var used = manifest.Resources.Values.Where(r => ResourceTypes.IsRunnable(r)).SelectMany(r => References(manifest, Texts(r)))
            .Concat(modules.Values.Where(m => !compute.Contains(m.Name)).SelectMany(m => m.Needs)).ToHashSet(StringComparer.Ordinal);

        // Its network is the one the apps' environment is created in, and that environment takes its place for the others.
        bool Goes(string module) => module == network?.Environment || (module != network?.Module && !used.Contains(module));
        if (network is not null)
        {
            compute.Add(network.Environment);
        }

        Drop(modules, [.. compute.Concat(compute.SelectMany(c => modules[c].Needs)).Distinct().Where(Goes)], dependents: false);

        var ordered = new List<AcaAzureModule>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (ordered.Count < modules.Count)
        {
            var ready = modules.Values.Where(m => !done.Contains(m.Name) && m.Needs.All(n => done.Contains(n) || !modules.ContainsKey(n)))
                .OrderBy(m => m.Name, StringComparer.Ordinal).ToList();
            if (ready.Count == 0)
            {
                throw new InvalidOperationException("These Azure resources need each other, so none can be created first: " +
                                                    string.Join(", ", modules.Keys.Where(m => !done.Contains(m)).Order(StringComparer.Ordinal)) + ".");
            }

            ordered.AddRange(ready);
            done.UnionWith(ready.Select(m => m.Name));
        }

        return (ordered, network);
    }

    private static AcaAppHostNetwork? NetworkOf(Dictionary<string, AcaAzureModule> modules)
    {
        var networks = new List<AcaAppHostNetwork>();
        foreach (var module in modules.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            if (module.Resource.ContainerAppsSubnet is { } parameter && module.Parameters[parameter]?.ToString() is { } subnet &&
                Reference().Match(subnet) is { Success: true } match && modules.ContainsKey(match.Groups["res"].Value))
            {
                networks.Add(new AcaAppHostNetwork(module.Name, subnet, match.Groups["res"].Value, module.Resource.ContainerAppsInternal));
            }
        }

        return networks.Count <= 1 ? networks.FirstOrDefault()
            : throw new InvalidOperationException($"The AppHost has more than one Container Apps environment in a virtual network ({string.Join(", ", networks.Select(n => n.Environment))}), " +
                                                  "and all apps run in one. List the others in ignoreResources.");
    }

    private static void Drop(Dictionary<string, AcaAzureModule> modules, IEnumerable<string> names, bool dependents)
    {
        var pending = new Stack<string>(names.ToList());
        while (pending.TryPop(out var name))
        {
            modules.Remove(name);
            if (dependents)
            {
                foreach (var module in modules.Values.Where(m => m.Needs.Contains(name)).Select(m => m.Name).ToList())
                {
                    pending.Push(module);
                }
            }
        }
    }

    /// <summary>The modules <paramref name="text"/> refers to, directly or through values and connection strings.</summary>
    public static IReadOnlySet<string> References(AspireManifest manifest, string text)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([text]);
        while (pending.TryPop(out var next))
        {
            foreach (var match in Reference().Matches(next).Cast<Match>())
            {
                var (name, property) = (match.Groups["res"].Value, match.Groups["property"].Value);
                if (!manifest.Resources.TryGetValue(name, out var resource))
                {
                    continue;
                }

                if (property is "outputs" or "secrets")
                {
                    if (ResourceTypes.IsAzureModule(resource.Type))
                    {
                        found.Add(name);
                    }
                }
                else if (seen.Add(name + "." + property))
                {
                    // A workload's endpoint leads nowhere; a connection string or a value can.
                    var inner = property == "connectionString" ? resource.ConnectionString
                        : property == "value" && resource.ExtensionData?.TryGetValue("value", out var v) == true ? v.ToString()
                        : null;
                    if (inner is not null)
                    {
                        pending.Push(inner);
                    }
                }
            }
        }

        return found;
    }

    /// <summary>Whatever of a workload can hold a placeholder.</summary>
    public static string Texts(AspireResource resource)
        => string.Join('\n', (resource.Env?.Values ?? Enumerable.Empty<string>())
            .Append(resource.ConnectionString)
            .Append(resource.ExtensionData?.TryGetValue("args", out var args) == true ? args.GetRawText() : null)
            .Concat(resource.Annotations?.Values ?? Enumerable.Empty<string>()));

    /// <summary>
    /// The identity module that Aspire made for a workload, or that the AppHost gave it: with a compute environment in
    /// the AppHost, the workload's generated deployment gets the identity's client ID. Null without one.
    /// </summary>
    public static string? IdentityOf(AspireResource workload)
        => ClientId().Match(Deployment(workload)) is { Success: true } match ? match.Groups["res"].Value : null;

    /// <summary>The Container Apps environment of the AppHost that a workload is meant for, or null without one.</summary>
    public static string? EnvironmentOf(AspireResource workload)
        => EnvironmentId().Match(Deployment(workload)) is { Success: true } match ? match.Groups["res"].Value : null;

    private static string Deployment(AspireResource resource)
        => resource.ExtensionData?.TryGetValue("deployment", out var d) == true && d.ValueKind == JsonValueKind.Object &&
           d.TryGetProperty("params", out var p) ? p.GetRawText() : "";

    private static JsonObject Object(AspireResource resource, string property)
        => resource.ExtensionData?.TryGetValue(property, out var value) == true && value.ValueKind == JsonValueKind.Object
            ? JsonObject.Create(value)! : [];

    // ── Names ─────────────────────────────────────────────────────────────────

    /// <summary>The deployments of <paramref name="module"/> start with this; what follows says what it was deployed with.</summary>
    public static string DeploymentPrefix(string module) => $"deployify-{(module.Length <= 40 ? module : module[..33] + "-" + Hash(module)[..6])}-";

    /// <summary>
    /// The name of the deployment of this content, so Azure's own history says whether it was deployed before. Azure
    /// keeps the names in the clear, so secret values count through a slow hash only.
    /// </summary>
    public static string DeploymentName(AcaAzureModule module, JsonObject parameters, IEnumerable<string> secrets, string group)
    {
        var text = new StringBuilder($"{module.Resource.ModuleHash}\n{group.ToLowerInvariant()}\n{parameters.ToJsonString()}");
        foreach (var secret in secrets)
        {
            text.Append('\n').Append(Convert.ToHexString(Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"deployify/{module.Name}/{group.ToLowerInvariant()}"), 100_000, HashAlgorithmName.SHA256, 32)));
        }

        return DeploymentPrefix(module.Name) + Hash(text.ToString())[..12];
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// The values as the module wants them. Aspire writes what it gets from C# as text, such as <c>"True"</c>, which
    /// Azure doesn't take for a <c>bool</c> or <c>int</c> parameter.
    /// </summary>
    public static JsonObject Typed(JsonObject values, string bicep)
    {
        var types = Parameter().Matches(bicep).GroupBy(m => m.Groups["name"].Value).ToDictionary(g => g.Key, g => g.First().Groups["type"].Value, StringComparer.OrdinalIgnoreCase);
        var result = new JsonObject();
        foreach (var (name, value) in values)
        {
            result[name] = value is JsonValue v && v.GetValueKind() == JsonValueKind.String
                ? types.GetValueOrDefault(name) switch
                {
                    "bool" when bool.TryParse(v.ToString(), out var b) => b,
                    "int" when long.TryParse(v.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
                    _ => v.DeepClone()
                }
                : value?.DeepClone();
        }

        return result;
    }

    [GeneratedRegex(@"\{(?<res>[A-Za-z0-9_-]+)\.(?<property>[A-Za-z0-9_-]+)")]
    private static partial Regex Reference();

    [GeneratedRegex(@"\{(?<res>[A-Za-z0-9_-]+)\.outputs\.AZURE_CONTAINER_(APPS_ENVIRONMENT|REGISTRY)_")]
    private static partial Regex ComputeOutput();

    [GeneratedRegex(@"\{(?<res>[A-Za-z0-9_-]+)\.outputs\.AZURE_CONTAINER_APPS_ENVIRONMENT_ID\}")]
    private static partial Regex EnvironmentId();

    [GeneratedRegex(@"\{(?<res>[A-Za-z0-9_-]+)\.outputs\.clientId\}")]
    private static partial Regex ClientId();

    [GeneratedRegex(@"^\s*param\s+(?<name>\w+)\s+(?<type>\w+)", RegexOptions.Multiline)]
    private static partial Regex Parameter();
}

/// <summary>
/// What Deployify knows of the Azure resources: what each module gave back, and the identity the apps share when the
/// AppHost gives them none of their own.
/// </summary>
internal sealed class AcaAzureState
{
    public static readonly AcaAzureState None = new();

    public Dictionary<string, IReadOnlyDictionary<string, string>> Outputs { get; } = new(StringComparer.Ordinal);

    public AcaManagedIdentity? SharedIdentity { get; init; }

    /// <summary>The default domain of the Container Apps environment; null while that is unknown.</summary>
    public string? Domain { get; init; }

    /// <summary>The AppHost's Container Apps environment that <c>aca.environmentName</c> stands in for (see <see cref="AcaAppHostNetwork"/>).</summary>
    public string? Environment { get; init; }

    /// <summary>The modules give roles to an identity the apps share (see <see cref="AcaAzureModule.WantsIdentity"/>).</summary>
    public bool SharesIdentity { get; init; }

    /// <summary>Each module with what an apply would do to it.</summary>
    public List<DiffEntry> Changes { get; } = [];

    public IReadOnlyList<IReferenceHandler> Handlers => [new OutputsHandler(this), new SecretsHandler(this)];

    /// <summary>The identity of an app, or null when it uses no Azure resource (or its identity isn't there yet).</summary>
    public AcaManagedIdentity? IdentityFor(AspireResource workload, AspireManifest manifest)
    {
        if (AcaAzureModules.IdentityOf(workload) is { } own)
        {
            return Outputs.TryGetValue(own, out var o) && o.TryGetValue("id", out var id) && o.TryGetValue("clientId", out var client)
                ? new AcaManagedIdentity(id, client, o.GetValueOrDefault("principalId", ""), o.GetValueOrDefault("principalName", ""))
                : null;
        }

        return SharesIdentity && AcaAzureModules.References(manifest, AcaAzureModules.Texts(workload)).Count > 0 ? SharedIdentity : null;
    }

    private string Output(string module, string name)
        => !Outputs.TryGetValue(module, out var outputs)
            ? throw new ExpressionException(ExpressionDiagnosticKind.MissingValue, $"The Azure resource '{module}' isn't created yet; apply creates it.")
            : outputs.TryGetValue(name, out var value)
                ? value
                : throw new ExpressionException(ExpressionDiagnosticKind.MissingValue, $"The Azure resource '{module}' has no output '{name}'.");

    /// <summary><c>{storage.outputs.blobEndpoint}</c></summary>
    private sealed class OutputsHandler(AcaAzureState state) : IReferenceHandler
    {
        public string Property => "outputs";

        public ValueTask<ResolvedValue> ResolveAsync(ReferenceContext context)
        {
            context.RequireArguments(1, "outputs.<name>");
            return ValueTask.FromResult(ResolvedValue.Text(state.Output(context.ResourceName, context.Arguments[0])));
        }
    }

    /// <summary><c>{vault.secrets.connectionstrings--db}</c>: a secret that a module wrote to a vault of the AppHost.</summary>
    private sealed class SecretsHandler(AcaAzureState state) : IReferenceHandler
    {
        public string Property => "secrets";

        public ValueTask<ResolvedValue> ResolveAsync(ReferenceContext context)
        {
            context.RequireArguments(1, "secrets.<name>");
            var vault = state.Outputs.ContainsKey(context.ResourceName) ? state.Output(context.ResourceName, "vaultUri").TrimEnd('/') : "";
            return ValueTask.FromResult(ResolvedValue.Of(new KeyVaultSecretPart(
                context.Reference.Placeholder, $"{vault}/secrets/{context.Arguments[0]}")));
        }
    }
}
