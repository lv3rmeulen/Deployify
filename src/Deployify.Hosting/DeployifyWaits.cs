using System.Collections.Generic;
using System.Linq;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Deployify.Core.Jobs;

namespace Deployify.Hosting;

/// <summary>
/// Writes the AppHost's waits (<c>WaitFor</c>, <c>WaitForStart</c>, <c>WaitForCompletion</c>)
/// into the manifest as the Deployify resource's entry. Aspire's manifest leaves them out, and
/// Deployify needs them to tell run-once jobs (a migration the API waits for to complete) from
/// services, whether it deploys from <c>aspire deploy</c> or from its own CLI.
/// </summary>
internal static class DeployifyWaits
{
    public static void Write(ManifestPublishingContext context, IEnumerable<IResource> resources)
    {
        var writer = context.Writer;
        writer.WriteString("type", JobAnnotations.WaitsResourceType);
        writer.WriteStartArray("waits");
        foreach (var resource in resources.Where(r => r is not DeployifyEnvironmentResource).OrderBy(r => r.Name, System.StringComparer.Ordinal))
        {
            foreach (var wait in resource.Annotations.OfType<WaitAnnotation>())
            {
                writer.WriteStartObject();
                writer.WriteString("resource", resource.Name);
                writer.WriteString("waitsFor", wait.Resource.Name);
                writer.WriteString("type", wait.WaitType switch
                {
                    WaitType.WaitForCompletion => "completion",
                    WaitType.WaitUntilStarted => "started",
                    _ => "healthy"
                });
                if (wait.WaitType == WaitType.WaitForCompletion)
                {
                    writer.WriteNumber("exitCode", wait.ExitCode);
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }
}
