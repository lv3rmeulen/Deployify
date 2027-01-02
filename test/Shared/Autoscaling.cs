using System.Text.Json;
using System.Text.Json.Nodes;
using Deployify.Core.Models;

namespace Deployify.Tests.Shared;

internal static class Autoscaling
{
    /// <summary>Scales a service between 2 and 10 pods on a target that deploys to Kubernetes, by <c>kubernetes.services</c>.</summary>
    public static EnvironmentConfig WithAutoscaling(this EnvironmentConfig config, string service)
    {
        var kubernetes = JsonNode.Parse(((JsonElement)config.TargetConfig["kubernetes"]!).GetRawText())!.AsObject();
        kubernetes["services"] = new JsonObject
        {
            [service] = new JsonObject { ["autoscaling"] = new JsonObject { ["minReplicas"] = 2, ["maxReplicas"] = 10 } }
        };
        config.TargetConfig["kubernetes"] = JsonSerializer.SerializeToElement(kubernetes);
        return config;
    }
}
