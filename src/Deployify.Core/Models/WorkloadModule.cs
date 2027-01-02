using System;
using System.IO;
using System.Text.Json;

namespace Deployify.Core.Models;

/// <summary>
/// The Bicep file that Aspire writes for a single project or container when the AppHost has an Azure environment for
/// it. Deployify generates its own deployment, but this file is the only place in Aspire's output that shows what
/// <c>PublishAsAzureContainerApp</c> and the like do to a workload.
/// </summary>
internal static class WorkloadModule
{
    /// <summary>The file's text, or null when the resource has none or it isn't next to the manifest.</summary>
    public static string? Read(AspireResource resource, string manifestDirectory)
    {
        if (!ResourceTypes.IsRunnable(resource) || resource.ExtensionData is null ||
            !resource.ExtensionData.TryGetValue("deployment", out var deployment) || deployment.ValueKind != JsonValueKind.Object ||
            !deployment.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var file = Path.GetFullPath(Path.Combine(manifestDirectory,
            path.GetString()!.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        return File.Exists(file) ? File.ReadAllText(file).ReplaceLineEndings("\n") : null;
    }
}
