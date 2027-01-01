namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Azure Container Apps-specific settings stored under targetConfig["aca"]
/// in deployify-state.json.
/// </summary>
public sealed class AcaTargetConfig
{
    /// <summary>Azure subscription ID.</summary>
    public string SubscriptionId { get; set; } = string.Empty;

    /// <summary>Azure resource group name. Apply creates it in <see cref="Location"/> if it does not exist.</summary>
    public string ResourceGroup { get; set; } = "deployify-rg";

    /// <summary>Azure region, e.g. "eastus", "westeurope".</summary>
    public string Location { get; set; } = "eastus";

    /// <summary>
    /// Container Apps Environment name.
    /// All apps in this deployment share one environment (and therefore one VNet injection).
    /// Apply creates it if it does not exist, in <see cref="SubnetId"/> or the AppHost's network when there is one. For
    /// dedicated workload profiles, create the environment yourself and Deployify uses it as it is.
    /// </summary>
    public string EnvironmentName { get; set; } = "deployify-env";

    /// <summary>
    /// Resource ID of an existing subnet, delegated to <c>Microsoft.App/environments</c>, in which apply creates the
    /// Container Apps environment. Null: the subnet the AppHost gives its environment (<c>WithDelegatedSubnet</c>), or else
    /// no virtual network.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SubnetId { get; set; }

    /// <summary>
    /// The environment gets no public address: only its virtual network reaches the apps, external ones too. The AppHost
    /// says the same with <c>WithInternalLoadBalancer</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool InternalEnvironment { get; set; }

    /// <summary>The network from the AppHost; filled in with what is known of its Azure resources.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal AcaWantedNetwork? AppHostNetwork { get; set; }

    /// <summary>
    /// Log Analytics workspace (in <see cref="ResourceGroup"/>) that a Container Apps environment
    /// Deployify creates sends its logs to; created too if it does not exist. Not used when the
    /// environment already exists.
    /// </summary>
    public string LogAnalyticsWorkspaceName { get; set; } = "deployify-logs";

    /// <summary>Default minimum number of replicas. 0 = scale to zero.</summary>
    public int MinReplicas { get; set; } = 0;

    /// <summary>Default maximum number of replicas.</summary>
    public int MaxReplicas { get; set; } = 3;

    /// <summary>Default CPU allocation in cores (e.g. 0.25, 0.5, 1.0).</summary>
    public double DefaultCpu { get; set; } = 0.25;

    /// <summary>Default memory allocation in Gi (e.g. "0.5Gi", "1.0Gi").</summary>
    public string DefaultMemory { get; set; } = "0.5Gi";

    /// <summary>
    /// Whether to generate ingress for services with HTTP bindings.
    /// External = publicly reachable; Internal = VNet-only.
    /// </summary>
    public AcaIngressType IngressType { get; set; } = AcaIngressType.External;

    /// <summary>
    /// Azure Container Registry login server, e.g. myregistry.azurecr.io. Publish creates the registry when it doesn't
    /// exist, if the images go there (<c>containerRegistry</c>).
    /// Used to configure ACR pull credentials on the environment.
    /// </summary>
    public string? AcrLoginServer { get; set; }

    /// <summary>Not used: containerapp commands don't accept a tenant, which comes from <c>az login</c>.</summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// Resource ID of a user-assigned managed identity that has AcrPull on the registry. Null: the
    /// app's system-assigned identity, which only exists once the app does, so apply first creates
    /// a new app with a placeholder image and gives its identity AcrPull (which needs the right to
    /// assign roles on the registry).
    /// </summary>
    public string? AcrIdentityResourceId { get; set; }

    /// <summary>
    /// Prefix of the Container App names: <c>{appPrefix}-{service}</c> (shortened to 32 characters
    /// with a hash when longer). Null: each app is named after its service. A PR environment from
    /// <c>env add --extends</c> gets its own, so it runs next to its base in the same resource group
    /// and Container Apps environment instead of over it.
    /// </summary>
    public string? AppPrefix { get; set; }

    /// <summary>
    /// What happens to the volumes of the AppHost's containers. <see cref="AcaVolumeMode.Refuse"/> (the
    /// default) stops plan and apply, since a Container App keeps nothing on its own disk;
    /// <see cref="AcaVolumeMode.AzureFiles"/> gives each volume an Azure Files share in
    /// <see cref="StorageAccount"/>; <see cref="AcaVolumeMode.Ephemeral"/> mounts an <c>EmptyDir</c>.
    /// </summary>
    public AcaVolumeMode Volumes { get; set; } = AcaVolumeMode.Refuse;

    /// <summary>
    /// The storage account that holds the volumes' Azure Files shares; apply creates it when it doesn't exist. Null: one
    /// that Deployify names.
    /// </summary>
    public string? StorageAccount { get; set; }

    /// <summary>The storage account's resource group; null: <see cref="ResourceGroup"/>.</summary>
    public string? StorageAccountResourceGroup { get; set; }

    /// <summary>
    /// Resource group of the Azure resources the AppHost describes (a storage account, a database); apply creates it
    /// when it's missing. Their names follow from it, so environments that share one share the resources. Null:
    /// <see cref="ResourceGroup"/>, or <c>{resourceGroup}-{appPrefix}</c> with an <see cref="AppPrefix"/>, so that a PR
    /// environment gets its own and not its base's database.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AzureResourceGroup { get; set; }

    /// <summary>The resource group that <see cref="AzureResourceGroup"/> comes down to.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string AzureGroup
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AzureResourceGroup))
            {
                return AzureResourceGroup.Trim();
            }

            // At most 90 characters, and no '.' at the end.
            var group = string.IsNullOrWhiteSpace(AppPrefix) ? ResourceGroup : $"{ResourceGroup}-{AppPrefix.Trim().TrimEnd('-')}";
            return group.Length <= 90 ? group : group[..90].TrimEnd('.', '-');
        }
    }

    /// <summary>Base port for services whose Aspire bindings carry no port.</summary>
    public int BasePort { get; set; } = 8080;

    /// <summary>
    /// Settings of single services, keyed by their Aspire resource name, over the defaults above and over what the
    /// AppHost sets with <c>WithDeployifyContainerApp</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public System.Collections.Generic.Dictionary<string, AcaServiceSettings>? Services { get; set; }

    /// <summary>
    /// HTTP path of every service's readiness probe, such as "/health"; a service with its own (the AppHost's
    /// <c>WithHttpProbe</c>) keeps that. Unset (the default), Container Apps only checks that the ingress port is
    /// open. Not on by default because Aspire's ServiceDefaults only map /health in the Development environment, so
    /// a Production app would never become ready.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HealthCheckPath { get; set; }

    /// <summary>
    /// HTTP path of every service's liveness probe, such as "/alive". Unset (the default), liveness only checks that
    /// the port is open: a failing liveness probe restarts the app, which doesn't bring back a database that is down,
    /// so don't use a path that checks the app's dependencies.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HealthCheckLivenessPath { get; set; }

    /// <summary>
    /// The Deployify environment this config belongs to. Not part of the config file: filled in
    /// from the environment's name, and written to every app as the deployify-env tag.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DeployifyEnvironment { get; set; }
}

public enum AcaIngressType
{
    External,
    Internal,
    None
}
