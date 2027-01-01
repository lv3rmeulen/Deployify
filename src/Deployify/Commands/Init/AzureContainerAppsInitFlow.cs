using System.Collections.Generic;
using System.CommandLine;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.AzureContainerApps;
using Spectre.Console;
using static Deployify.Commands.Init.TargetInitFlows;

namespace Deployify.Commands.Init;

/// <summary>Azure Container Apps.</summary>
internal sealed class AzureContainerAppsInitFlow : ITargetInitFlow
{
    private readonly Option<string?> _subscription = new("--aca-subscription")
    {
        Description = "Azure subscription ID."
    };

    private readonly Option<string> _resourceGroup = new("--aca-resource-group")
    {
        Description = "Azure resource group.",
        DefaultValueFactory = _ => "deployify-rg"
    };

    private readonly Option<string> _location = new("--aca-location")
    {
        Description = "Azure region.",
        DefaultValueFactory = _ => "eastus"
    };

    private readonly Option<string> _environment = new("--aca-environment")
    {
        Description = "Container Apps environment name.",
        DefaultValueFactory = _ => "deployify-env"
    };

    private readonly Option<string?> _acr = new("--aca-acr")
    {
        Description = "Azure Container Registry login server, such as myregistry.azurecr.io. Publish creates the registry when it doesn't exist."
    };

    public IReadOnlyList<DeploymentTargetType> Targets { get; } = [DeploymentTargetType.AzureContainerApps];

    public IEnumerable<Option> Options => [_subscription, _resourceGroup, _location, _environment, _acr];

    public Dictionary<string, object?> FromOptions(DeploymentTargetType target, ParseResult parseResult, InitContext context)
        => Config(
            parseResult.GetValue(_subscription), parseResult.GetValue(_resourceGroup), parseResult.GetValue(_location),
            parseResult.GetValue(_environment), parseResult.GetValue(_acr));

    public async Task<Dictionary<string, object?>> PromptAsync(DeploymentTargetType target, InitContext context, CancellationToken ct)
    {
        AnsiConsole.MarkupLine("[dim]Azure Container Apps settings:[/]");
        var subscription = await ConsolePrompts.AskAsync("Subscription ID:", string.Empty, ct);
        var resourceGroup = await ConsolePrompts.AskAsync("Resource group:", "deployify-rg", ct);
        var location = await ConsolePrompts.AskAsync("Location:", "eastus", ct);
        var environment = await ConsolePrompts.AskAsync("Container Apps environment name:", "deployify-env", ct);
        // Without a registry there is nowhere for Azure to pull the images from.
        var acr = context.ContainerRegistry is null &&
                  await ConsolePrompts.ConfirmAsync("Create an Azure Container Registry for the images, on the first publish?", defaultValue: true, ct)
            ? await ConsolePrompts.AskAsync("ACR login server:", NewRegistry(), ct)
            : await ConsolePrompts.AskAsync("ACR login server [dim](blank to skip)[/]:", DefaultAcr(context.ContainerRegistry), ct);
        return Config(subscription, resourceGroup, location, environment, acr);
    }

    public string? Registry(Dictionary<string, object?> targetConfig) => (targetConfig["aca"] as AcaTargetConfig)?.AcrLoginServer;

    /// <summary>A name that is most likely free: registry names are shared by all of Azure.</summary>
    private static string NewRegistry() => $"deployify{System.Guid.NewGuid().ToString("N")[..8]}.azurecr.io";

    /// <summary>The registry the images go to, when that is an Azure one.</summary>
    private static string DefaultAcr(string? registry)
        => registry?.Split('/')[0] is { } host && host.EndsWith(".azurecr.io", System.StringComparison.OrdinalIgnoreCase) ? host : string.Empty;

    private static Dictionary<string, object?> Config(
        string? subscription, string? resourceGroup, string? location, string? environment, string? acr)
        => new()
        {
            ["aca"] = new AcaTargetConfig
            {
                SubscriptionId = OrDefault(subscription, string.Empty),
                ResourceGroup = OrDefault(resourceGroup, "deployify-rg"),
                Location = OrDefault(location, "eastus"),
                EnvironmentName = OrDefault(environment, "deployify-env"),
                AcrLoginServer = OrNull(acr)
            }
        };
}
