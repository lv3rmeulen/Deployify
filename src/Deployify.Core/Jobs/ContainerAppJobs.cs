using System.Collections.Generic;
using System.Text.RegularExpressions;
using Deployify.Core.Models;

namespace Deployify.Core.Jobs;

/// <summary>
/// The workloads the AppHost deploys as Container Apps jobs with Aspire's own <c>PublishAsAzureContainerAppJob</c> and
/// <c>PublishAsScheduledAzureContainerAppJob</c>. In the manifest they look like any other workload; only the Bicep file
/// Aspire writes for them says what they are. What it says is kept as an annotation, so a manifest read back from state,
/// without that file, still has it.
/// </summary>
internal static partial class ContainerAppJobs
{
    /// <summary>What starts the job: a cron expression, <see cref="Manual"/> or <see cref="Other"/>.</summary>
    public const string Annotation = "deployify.io/container-app-job";

    /// <summary>Somebody starts it, by hand or from a script.</summary>
    public const string Manual = "manual";

    /// <summary>Events start it, or something Deployify can't read.</summary>
    public const string Other = "other";

    /// <summary>Puts the annotation on the manifest's Container Apps jobs.</summary>
    public static void Annotate(AspireManifest manifest, string manifestDirectory)
    {
        foreach (var resource in manifest.Resources.Values)
        {
            if (WorkloadModule.Read(resource, manifestDirectory) is { } bicep && Job().IsMatch(bicep))
            {
                resource.Annotations ??= [];
                resource.Annotations[Annotation] = Trigger(bicep);
            }
        }
    }

    /// <summary>What starts the job the AppHost makes of <paramref name="resource"/> on Container Apps; null when it isn't one there.</summary>
    public static string? TriggerOf(AspireResource resource, EnvironmentConfig config)
        => config.Target == DeploymentTargetType.AzureContainerApps ? resource.Annotations?.GetValueOrDefault(Annotation) : null;

    /// <summary>The cron expression of a job that Azure starts on a schedule, or null.</summary>
    public static string? ScheduleOf(AspireResource resource, EnvironmentConfig config)
        => TriggerOf(resource, config) is { } trigger and not (Manual or Other) ? trigger : null;

    private static string Trigger(string bicep)
        => TriggerType().Match(bicep).Groups["type"].Value switch
        {
            "Schedule" when Cron().Match(bicep) is { Success: true } cron => cron.Groups["cron"].Value,
            "Manual" => Manual,
            _ => Other
        };

    [GeneratedRegex(@"^resource\s+\w+\s+'Microsoft\.App/jobs@", RegexOptions.Multiline)]
    private static partial Regex Job();

    [GeneratedRegex(@"^\s*triggerType:\s*'(?<type>\w+)'\s*$", RegexOptions.Multiline)]
    private static partial Regex TriggerType();

    [GeneratedRegex(@"^\s*cronExpression:\s*'(?<cron>[^'$\\]+)'\s*$", RegexOptions.Multiline)]
    private static partial Regex Cron();
}
