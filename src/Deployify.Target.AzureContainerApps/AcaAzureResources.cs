using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The Azure resources an AppHost describes (<c>AddAzureStorage</c>, <c>AddAzurePostgresFlexibleServer</c>, a Bicep
/// template): apply deploys their modules before the services, in the order they need each other, and gives the services
/// their addresses and an identity with access to them. A module that was deployed before with the same content is left
/// alone; the deployments in the resource group are the record of that. Nothing is deleted when it leaves the AppHost.
/// </summary>
public sealed partial class AcaDeploymentTarget : IInfrastructureTarget
{
    public IReadOnlyCollection<string> AdditionalResourceTypes { get; } = [ResourceTypes.AzureBicepV0, ResourceTypes.AzureBicepV1];

    /// <summary>What Azure has, as read: the deployments of each resource group, and the apps' shared identity.</summary>
    private sealed class AzureFacts
    {
        /// <summary>Why Azure couldn't be asked; null when it was.</summary>
        public string? Unknown { get; init; }

        public ConcurrentDictionary<string, IReadOnlyList<AcaModuleDeployment>> Deployments { get; } = new(StringComparer.OrdinalIgnoreCase);

        public AcaManagedIdentity? SharedIdentity { get; set; }

        /// <summary>The Container Apps environment; only read when the AppHost has a network for it, or an app's address needs its domain.</summary>
        public AcaEnvironment? Environment { get; set; }
    }

    private readonly ConcurrentDictionary<string, AzureFacts> _azure = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The manifest's apps, with what is known of the Azure resources they use.</summary>
    private async Task<IReadOnlyList<AcaApp>> AppsAsync(AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, CancellationToken ct)
        => await _generator.GenerateAsync(manifest, config, cfg, ct, await AzureStateAsync(manifest, config, cfg, ct));

    /// <summary>
    /// What the AppHost's modules gave back when they were last deployed, and what an apply would do to each. Asks
    /// Azure once per process, and nothing at all for an AppHost without Azure resources.
    /// </summary>
    private async Task<AcaAzureState> AzureStateAsync(AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, CancellationToken ct)
    {
        var modules = AcaAzureModules.Read(manifest, config.IgnoreResources);
        var needsDomain = AcaPublicAddress.IsUsed(manifest, cfg);
        if (modules.Count == 0 && !needsDomain)
        {
            return AcaAzureState.None;
        }

        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            cfg.SubscriptionId = await Client(cfg).GetCurrentSubscriptionAsync(ct) ?? string.Empty;
        }

        var key = FactsKey(cfg);
        if (!_azure.TryGetValue(key, out var facts))
        {
            try
            {
                facts = string.IsNullOrWhiteSpace(cfg.SubscriptionId)
                    ? new AzureFacts { Unknown = "no Azure subscription is set or signed in to" }
                    : await ReadFactsAsync(modules, manifest, config.IgnoreResources, cfg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not read the Azure resources of the AppHost ({Message}); what services need to know of them stays open.", ex.Message);
                facts = new AzureFacts { Unknown = ex.Message };
            }

            _azure[key] = facts;
        }

        return await EvaluateAsync(modules, facts, manifest, config, cfg, ct);
    }

    private async Task<IReadOnlyList<DiffEntry>> AzureDiffAsync(AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, CancellationToken ct)
        => (await AzureStateAsync(manifest, config, cfg, ct)).Changes;

    private static string FactsKey(AcaTargetConfig cfg) => $"{cfg.SubscriptionId}/{cfg.AzureGroup}/{cfg.DeployifyEnvironment}";

    private async Task<AzureFacts> ReadFactsAsync(
        IReadOnlyList<AcaAzureModule> modules, AspireManifest manifest, IReadOnlyCollection<string> ignore, AcaTargetConfig cfg, CancellationToken ct)
    {
        var client = Client(cfg);
        var facts = new AzureFacts();
        var text = JsonSerializer.Serialize(manifest);
        foreach (var (subscription, group) in modules.Where(m => m.ResourceGroup?.Contains('{') != true)
                     .Select(m => (m.Subscription, Group: m.ResourceGroup ?? cfg.AzureGroup)).Distinct())
        {
            var all = await client.ListModuleDeploymentsAsync(group, subscription, ct);

            // A listing may leave out what a deployment gave back; a look at the deployment itself doesn't.
            var prefixes = modules.Where(m => text.Contains($"{{{m.Name}.outputs.", StringComparison.Ordinal) || text.Contains($"{{{m.Name}.secrets.", StringComparison.Ordinal))
                .Select(m => AcaAzureModules.DeploymentPrefix(m.Name)).ToList();
            var complete = new List<AcaModuleDeployment>();
            foreach (var deployment in all)
            {
                complete.Add(deployment is { Succeeded: true, Outputs: null } && prefixes.Any(p => deployment.Name.StartsWith(p, StringComparison.Ordinal))
                    ? deployment with { Outputs = await client.GetDeploymentOutputsAsync(deployment.Name, group, subscription, ct) }
                    : deployment);
            }

            facts.Deployments[GroupKey(subscription, group)] = complete;
        }

        if (modules.Any(m => m.WantsIdentity))
        {
            facts.SharedIdentity = await client.GetIdentityAsync(SharedIdentityName(cfg), cfg.AzureGroup, ct);
        }

        if (AcaPublicAddress.IsUsed(manifest, cfg) || AcaAzureModules.Network(manifest, ignore) is not null)
        {
            facts.Environment = await client.GetEnvironmentAsync(ct);
        }

        return facts;
    }

    private static string GroupKey(string? subscription, string group) => $"{subscription}/{group}";

    /// <summary>The identity the apps share has the Deployify environment in its name, as the name of a database user can be it.</summary>
    internal static string SharedIdentityName(AcaTargetConfig cfg)
        => $"deployify-{Deployify.Core.State.EnvironmentScopedSettings.NamespaceLabel(cfg.DeployifyEnvironment ?? "apps")}-apps";

    /// <summary>Goes through the modules in order, each with what the ones before it gave back.</summary>
    private async Task<AcaAzureState> EvaluateAsync(
        IReadOnlyList<AcaAzureModule> modules, AzureFacts facts, AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, CancellationToken ct)
    {
        var network = AcaAzureModules.Network(manifest, config.IgnoreResources);
        var state = new AcaAzureState
        {
            SharesIdentity = modules.Any(m => m.WantsIdentity), SharedIdentity = facts.SharedIdentity, Environment = network?.Environment, Domain = facts.Environment?.DefaultDomain
        };
        if (network is not null && facts.Environment is not null)
        {
            state.Outputs[network.Environment] = facts.Environment.Outputs;
        }

        foreach (var module in modules)
        {
            var (group, name, _, pending) = await PrepareAsync(module, modules, state, manifest, config, cfg, ct);
            var deployed = group is null ? [] : Deployments(facts, module, group);
            var same = name is null ? null : deployed.FirstOrDefault(d => d.Name == name && d.Succeeded);

            // Until it is deployed again, what the last deployment gave back still holds.
            if ((same ?? deployed.Where(d => d.Succeeded).MaxBy(d => d.Time, StringComparer.Ordinal)) is { } last)
            {
                state.Outputs[module.Name] = last.Outputs ?? new Dictionary<string, string>();
            }

            state.Changes.Add(new DiffEntry
            {
                ServiceName = module.Name,
                Field = "azure",
                Kind = facts.Unknown is not null ? DiffKind.Unknown
                    : same is not null ? DiffKind.Unchanged
                    : deployed.Count > 0 ? DiffKind.Changed
                    : DiffKind.Added,
                Reason = facts.Unknown ?? (same is not null ? null
                    : deployed.Count > 0 && !deployed.Any(d => d.Succeeded) ? "its last deployment failed"
                    : pending is not null && deployed.Count > 0 ? $"{pending} changes first" : null)
            });
        }

        if (network is not null)
        {
            var subnet = await AcaManifestGenerator.Resolver(manifest, config, cfg, state).Expressions.ResolveAsync(network.Subnet, ct);
            var group = modules.FirstOrDefault(m => m.Name == network.Module)?.ResourceGroup is null ? cfg.AzureGroup : null;
            cfg.AppHostNetwork = new AcaWantedNetwork(subnet.UnresolvedPlaceholders.Any() ? null : subnet.ToString(), group, network.Internal, network.Environment);
        }

        return state;
    }

    private static IReadOnlyList<AcaModuleDeployment> Deployments(AzureFacts facts, AcaAzureModule module, string group)
    {
        var prefix = AcaAzureModules.DeploymentPrefix(module.Name);
        return [.. facts.Deployments.GetValueOrDefault(GroupKey(module.Subscription, group), [])
            .Where(d => d.Name.Length == prefix.Length + 12 && d.Name.StartsWith(prefix, StringComparison.Ordinal))];
    }

    /// <summary>
    /// A module's resource group, deployment name and parameter values, as far as they are known: <c>Pending</c> names
    /// the module that has to be deployed first. A parameter that nothing will fill in stops the run.
    /// </summary>
    private async Task<(string? Group, string? Name, JsonObject Parameters, string? Pending)> PrepareAsync(
        AcaAzureModule module, IReadOnlyList<AcaAzureModule> modules, AcaAzureState state,
        AspireManifest manifest, EnvironmentConfig config, AcaTargetConfig cfg, CancellationToken ct)
    {
        // What a changed module gives back may change with it.
        string? pending = module.Needs.FirstOrDefault(n => state.Changes.Any(c => c.ServiceName == n && c.Kind is not (DiffKind.Unchanged or DiffKind.Unknown)));
        var resolver = AcaManifestGenerator.Resolver(manifest, config, cfg, state);
        var secrets = new List<string>();

        async Task<JsonNode?> ResolveAsync(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    var result = new JsonObject();
                    foreach (var (name, value) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        result[name] = await ResolveAsync(value);
                    }

                    return result;
                case JsonArray a:
                    var items = new JsonArray();
                    foreach (var item in a)
                    {
                        items.Add(await ResolveAsync(item));
                    }

                    return items;
                case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                    return await TextAsync(v.ToString());
                default:
                    return node?.DeepClone();
            }
        }

        async Task<string> TextAsync(string text)
        {
            var value = await resolver.Expressions.ResolveAsync(text, ct);
            if (value.Parts.OfType<KeyVaultSecretPart>().FirstOrDefault() is { } secret)
            {
                throw new InvalidOperationException($"The Azure resource '{module.Name}' takes the Key Vault secret {secret.Placeholder} as a parameter, " +
                                                    "which Deployify can't read. Let the module refer to the vault instead.");
            }

            foreach (var open in value.UnresolvedPlaceholders)
            {
                if (string.IsNullOrEmpty(state.Domain) && open.Contains(".bindings.", StringComparison.Ordinal))
                {
                    pending ??= "the Container Apps environment";
                    continue;
                }

                if (state.Environment is { } environment && !state.Outputs.ContainsKey(environment) && open.StartsWith($"{{{environment}.outputs.", StringComparison.Ordinal))
                {
                    pending ??= "the Container Apps environment";
                    continue;
                }

                var source = modules.FirstOrDefault(m => open.StartsWith($"{{{m.Name}.outputs.", StringComparison.Ordinal))?.Name;
                if (source is null || state.Outputs.ContainsKey(source))
                {
                    throw new InvalidOperationException($"The Azure resource '{module.Name}' needs {open}, which has no value" + (source is null && open.Contains(".outputs.", StringComparison.Ordinal)
                        ? ": that resource isn't deployed (ignoreResources). Ignore this one too."
                        : ". Give the parameter one, in the environment's parameters or as an environment variable."));
                }

                pending ??= source;
            }

            if (value.IsSecret)
            {
                secrets.Add(value.ToString());
            }

            return value.ToString();
        }

        var group = module.ResourceGroup is null ? cfg.AzureGroup : await TextAsync(module.ResourceGroup);
        var parameters = (await ResolveAsync(module.Parameters))!.AsObject();
        if (module.WantsIdentity)
        {
            if (state.SharedIdentity is { } identity)
            {
                parameters["principalId"] = identity.PrincipalId;
                Fill("principalType", "ServicePrincipal");
                Fill("principalName", identity.Name);
            }
            else
            {
                pending ??= "the identity of the apps";
            }
        }

        if (pending is not null)
        {
            return (group.Contains('{') ? null : group, null, parameters, pending);
        }

        // Secrets count apart (see DeploymentName): blanked here, but not in what is deployed.
        var shown = JsonNode.Parse(secrets.Where(s => s.Length > 0).Aggregate(parameters.ToJsonString(),
            (json, secret) => json.Replace(JsonValue.Create(secret).ToJsonString(), "\"\"", StringComparison.Ordinal)))!.AsObject();
        return (group, AcaAzureModules.DeploymentName(module, shown, secrets, group), parameters, null);

        void Fill(string name, string value)
        {
            if (module.Blank(name))
            {
                parameters[name] = value;
            }
        }
    }

    /// <summary>
    /// Stops plan, generate and apply when a module's file is missing. Comparing takes its hash only: a drift check
    /// reads the manifest that was deployed, which has the hash and not the file.
    /// </summary>
    private static void CheckAzureModules(IReadOnlyList<AcaAzureModule> modules, bool needsFile = false)
    {
        if (modules.FirstOrDefault(m => needsFile ? m.Resource.ModuleFile is null : m.Resource.ModuleHash is null) is { } missing)
        {
            throw new InvalidOperationException($"The Bicep file of the Azure resource '{missing.Name}' ({missing.Resource.Path}) isn't next to the manifest. " +
                                                "Generate the manifest again, or copy its .bicep files along with it.");
        }
    }

    /// <summary>Waits before a module is tried again. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> ModuleRetryDelay { get; init; } = Task.Delay;

    public async Task ProvisionAsync(InfrastructureRequest request, CancellationToken ct = default)
    {
        var (manifest, config) = (request.Manifest, request.Config);
        CheckEnvironments(manifest, config);
        var modules = AcaAzureModules.Read(manifest, config.IgnoreResources);
        var needsDomain = AcaPublicAddress.IsUsed(manifest, GetConfig(config));
        if (modules.Count == 0 && !needsDomain)
        {
            return;
        }

        CheckAzureModules(modules, needsFile: true);
        var cfg = await ConfigWithSubscriptionAsync(config, ct);
        if (modules.Count > 0 && string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            throw new InvalidOperationException("The AppHost's Azure resources need a subscription: set aca.subscriptionId, or run 'az login'.");
        }

        var client = Client(cfg);
        var facts = await ReadFactsAsync(modules, manifest, config.IgnoreResources, cfg, ct);
        _azure[FactsKey(cfg)] = facts;
        var reporting = new Lock();
        void Report(string resource, string message)
        {
            lock (reporting)
            {
                request.OnProgress?.Invoke(resource, message);
            }
        }

        var changes = (await EvaluateAsync(modules, facts, manifest, config, cfg, ct)).Changes;
        if ((AcaNetwork.SettingsProblem(cfg) ?? (facts.Environment is null ? null : AcaNetwork.Mismatch(cfg, facts.Environment))) is { } problem)
        {
            throw new InvalidOperationException(problem);
        }

        if (changes.Any(c => c.Kind != DiffKind.Unchanged))
        {
            if (modules.Any(m => m.ResourceGroup is null || m.WantsIdentity))
            {
                await client.EnsureGroupAsync(cfg.AzureGroup, ct);
            }

            if (modules.Any(m => m.WantsIdentity) && facts.SharedIdentity is null)
            {
                facts.SharedIdentity = await client.CreateIdentityAsync(SharedIdentityName(cfg), cfg.AzureGroup, ct);
                Report(facts.SharedIdentity.Name, "created the identity the apps use for Azure");
            }

            await client.EnsureBicepAsync(ct);
        }

        // Wave by wave: what nothing waits for any more is deployed side by side, since a database takes minutes.
        while (true)
        {
            var state = await EvaluateAsync(modules, facts, manifest, config, cfg, ct);
            var wave = new List<(AcaAzureModule Module, string Group, string Name, JsonObject Parameters)>();
            foreach (var module in modules.Where(m => state.Changes.Any(c => c.ServiceName == m.Name && c.Kind != DiffKind.Unchanged)))
            {
                var (group, name, parameters, _) = await PrepareAsync(module, modules, state, manifest, config, cfg, ct);
                if (name is not null)
                {
                    wave.Add((module, group!, name, parameters));
                }
            }

            if (wave.Count == 0)
            {
                if (facts.Environment is not null || (state.Environment is null && !needsDomain))
                {
                    break;
                }

                // Its network, if it has one, is there now. What needs the environment itself comes after it: a DNS zone, or its domain in an app's address.
                Report(cfg.EnvironmentName, $"creating the Container Apps environment{(AcaNetwork.Wanted(cfg) is null ? "" : " in its virtual network")}; this takes a few minutes");
                await EnsureEnvironmentAsync(cfg, client, ct);
                facts.Environment = await client.GetEnvironmentAsync(ct)
                                    ?? throw new InvalidOperationException($"Azure doesn't show the Container Apps environment '{cfg.EnvironmentName}' that was just created. Run apply again.");
                Report(cfg.EnvironmentName, "Container Apps environment ready");
                continue;
            }

            var failures = (await Task.WhenAll(wave.Select(async m =>
            {
                try
                {
                    var clock = Stopwatch.StartNew();
                    Report(m.Module.Name, "deploying the Azure resource");
                    var deployed = await DeployModuleAsync(m.Module, m.Group, m.Name, m.Parameters, client, ct);
                    facts.Deployments.AddOrUpdate(GroupKey(m.Module.Subscription, m.Group), [deployed], (_, all) => [.. all.Where(d => d.Name != deployed.Name), deployed]);
                    Report(m.Module.Name, $"Azure resource ready ({Math.Max(1, (int)clock.Elapsed.TotalSeconds)}s)");
                    return null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return $"{m.Module.Name}: {ex.Message}";
                }
            }))).OfType<string>().ToList();
            if (failures.Count > 0)
            {
                throw new InvalidOperationException("Azure resources could not be deployed, so no service was: " + string.Join(Environment.NewLine, failures));
            }
        }

        if (needsDomain && string.IsNullOrEmpty(facts.Environment?.DefaultDomain))
        {
            throw new InvalidOperationException($"Azure doesn't say what the default domain of the Container Apps environment '{cfg.EnvironmentName}' is, which services need to call each other. Is it still being created?");
        }

        // The specs plan wrote don't have what was only known now.
        await GenerateAsync(manifest, config, request.OutputDirectory, ct);
        if (_generator.Unresolved.FirstOrDefault(u => modules.Any(m => u.StartsWith($"{{{m.Name}.", StringComparison.Ordinal))) is { } open)
        {
            throw new InvalidOperationException($"The services need {open}, which the Azure resource doesn't give.");
        }
    }

    private async Task<AcaModuleDeployment> DeployModuleAsync(
        AcaAzureModule module, string group, string name, JsonObject parameters, AcaCliClient client, CancellationToken ct)
    {
        var typed = AcaAzureModules.Typed(parameters, await File.ReadAllTextAsync(module.Resource.ModuleFile!, ct));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await client.DeployModuleAsync(module.Resource.ModuleFile!, name, group, module.Subscription, typed, ct);
            }
            catch (InvalidOperationException ex) when (attempt < 6 && ex.Message.Contains("PrincipalNotFound", StringComparison.OrdinalIgnoreCase))
            {
                // An identity made a moment ago isn't known everywhere yet.
                await ModuleRetryDelay(TimeSpan.FromSeconds(20), ct);
            }
        }
    }

    // ── Destroy ───────────────────────────────────────────────────────────────

    /// <summary>
    /// With <c>--volumes</c>: the resource group of the AppHost's Azure resources, with their data, when Deployify made it
    /// for this environment alone. In the apps' own resource group they stay, next to what Deployify didn't create.
    /// </summary>
    public async Task<IReadOnlyList<string>> DestroyEnvironmentAsync(EnvironmentConfig config, DeleteOptions options, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        if (!options.RemoveVolumes || IsAppsGroup(cfg))
        {
            return [];
        }

        var client = Client(cfg);
        var (exists, managed, environment) = await client.GetGroupOwnershipAsync(cfg.AzureGroup, ct);
        if (!exists || !managed || environment is null || environment != cfg.DeployifyEnvironment)
        {
            return [];
        }

        // An environment in the group's network would keep Azure from deleting that.
        var removed = new List<string>();
        if (await client.GetEnvironmentAsync(ct) is { SubnetId: { } subnet } own && AcaNetwork.IsInGroup(subnet, cfg.AzureGroup))
        {
            var inUse = await client.ListInEnvironmentAsync(own, ct);
            if (!own.Managed || inUse.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The Container Apps environment '{own.Name}' is in a virtual network of resource group '{cfg.AzureGroup}', so the group can't be deleted before it, and " +
                    (inUse.Count > 0 ? $"it still runs {string.Join(", ", inUse)}." : "Deployify didn't create it.") + " Delete it yourself, then destroy again.");
            }

            await client.DeleteEnvironmentAsync(ct);
            removed.Add($"Container Apps environment '{own.Name}', which was in the AppHost's virtual network");
        }

        await client.DeleteGroupAsync(cfg.AzureGroup, ct);
        return [.. removed, $"resource group '{cfg.AzureGroup}', with the AppHost's Azure resources and their data (Azure finishes this in the background)"];
    }

    private static bool IsAppsGroup(AcaTargetConfig cfg) => string.Equals(cfg.AzureGroup, cfg.ResourceGroup, StringComparison.OrdinalIgnoreCase);

    private static string AzureKept(AcaTargetConfig cfg, DeleteOptions options)
        => IsAppsGroup(cfg) ? $"any Azure resources that came from the AppHost, with their data (in resource group '{cfg.ResourceGroup}')"
            : options.RemoveVolumes ? $"the resource group '{cfg.AzureGroup}' of the AppHost's Azure resources, unless Deployify created it for this environment"
            : $"the resource group '{cfg.AzureGroup}' with the AppHost's Azure resources and their data, if it has any (--volumes removes it)";
}
