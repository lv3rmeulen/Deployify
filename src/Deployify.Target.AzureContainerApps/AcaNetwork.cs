using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// The network that the AppHost gives its Container Apps environment (<c>WithDelegatedSubnet</c>).
/// </summary>
/// <param name="Environment">The environment's resource in the AppHost; the apps run in <c>aca.environmentName</c>, created in this subnet.</param>
/// <param name="Subnet">The subnet's ID, as the manifest has it: <c>{vnet.outputs.apps_Id}</c>.</param>
/// <param name="Module">The module that creates the subnet.</param>
/// <param name="Internal">Only the network can reach the apps (<c>WithInternalLoadBalancer</c>).</param>
internal sealed record AcaAppHostNetwork(string Environment, string Subnet, string Module, bool Internal);

/// <summary>The network the Container Apps environment should be in.</summary>
/// <param name="SubnetId">Null when the subnet isn't created yet.</param>
/// <param name="Group">The resource group the subnet will be in, when that is known.</param>
/// <param name="Source">The environment's resource in the AppHost; null when <c>aca.subnetId</c> says it.</param>
internal sealed record AcaWantedNetwork(string? SubnetId, string? Group, bool Internal, string? Source);

/// <summary>A Container Apps environment as it is in Azure.</summary>
internal sealed record AcaEnvironment(
    string Name, string Id, string Location, string DefaultDomain, string StaticIp, string? SubnetId, bool Internal, bool Managed)
{
    /// <summary>What Aspire's module for an environment gives back, for the modules that use it (the DNS zone of an internal one).</summary>
    public IReadOnlyDictionary<string, string> Outputs => new Dictionary<string, string>
    {
        ["AZURE_CONTAINER_APPS_ENVIRONMENT_NAME"] = Name,
        ["AZURE_CONTAINER_APPS_ENVIRONMENT_ID"] = Id,
        ["AZURE_CONTAINER_APPS_ENVIRONMENT_LOCATION"] = Location.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant(),
        ["AZURE_CONTAINER_APPS_ENVIRONMENT_DEFAULT_DOMAIN"] = DefaultDomain,
        ["AZURE_CONTAINER_APPS_ENVIRONMENT_STATIC_IP"] = StaticIp
    };
}

internal static partial class AcaNetwork
{
    /// <summary>The network to create the environment in, or null for none: <c>aca.subnetId</c>, or else what the AppHost says.</summary>
    public static AcaWantedNetwork? Wanted(AcaTargetConfig cfg)
        => !string.IsNullOrWhiteSpace(cfg.SubnetId)
            ? new AcaWantedNetwork(cfg.SubnetId.Trim(), null, cfg.InternalEnvironment || cfg.AppHostNetwork?.Internal == true, null)
            : cfg.AppHostNetwork is { } network ? network with { Internal = network.Internal || cfg.InternalEnvironment } : null;

    /// <summary>What is wrong with the network settings themselves, or null.</summary>
    public static string? SettingsProblem(AcaTargetConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.SubnetId) && !SubnetId().IsMatch(cfg.SubnetId.Trim()))
        {
            return $"aca.subnetId is '{cfg.SubnetId}', which isn't the resource ID of a subnet " +
                   "(/subscriptions/.../resourceGroups/.../providers/Microsoft.Network/virtualNetworks/.../subnets/...). 'az network vnet subnet show' gives it.";
        }

        return cfg.InternalEnvironment && Wanted(cfg) is null
            ? "aca.internalEnvironment needs a virtual network: set aca.subnetId, or give the AppHost's Container Apps environment a subnet with WithDelegatedSubnet."
            : null;
    }

    /// <summary>
    /// Why an environment that exists isn't in the network it should be in, or null when it is. Azure can't move one, and
    /// apps in the wrong network would run without reaching a database that only has a private endpoint.
    /// </summary>
    public static string? Mismatch(AcaTargetConfig cfg, AcaEnvironment environment)
    {
        if (Wanted(cfg) is not { } wanted)
        {
            return null;
        }

        var inPlace = environment.SubnetId is { } subnet &&
                      (wanted.SubnetId is not null ? string.Equals(subnet, wanted.SubnetId, StringComparison.OrdinalIgnoreCase)
                          : wanted.Group is null || IsInGroup(subnet, wanted.Group));
        var problem = !inPlace ? $"isn't in the virtual network that {(wanted.Source is null ? "aca.subnetId names" : "the AppHost gives it")}"
            : wanted.Internal && !environment.Internal ? "can be reached from the internet, where it should be internal"
            : null;
        return problem is null ? null
            : $"The Container Apps environment '{cfg.EnvironmentName}' exists already and {problem}, and Azure can't change that later. " +
              "Set aca.environmentName to a new name, so that apply creates one that is; apps that already run in the old one have to be removed first (destroy). To keep this environment, " +
              (wanted.Source is null ? "change aca.subnetId and aca.internalEnvironment to match it." : $"add '{wanted.Source}' to ignoreResources.");
    }

    public static bool IsInGroup(string resourceId, string group)
        => resourceId.Contains($"/resourceGroups/{group}/", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\\.Network/virtualNetworks/[^/]+/subnets/[^/]+$", RegexOptions.IgnoreCase)]
    private static partial Regex SubnetId();
}
