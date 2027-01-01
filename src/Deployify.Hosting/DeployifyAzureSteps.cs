using System;
using System.Linq;
using System.Threading.Tasks;
using Aspire.Hosting.Pipelines;
using Deployify.Core.Deployments;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Deployify.Core.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Deployify.Hosting;

/// <summary>
/// Aspire's Azure integrations create the AppHost's Azure resources themselves when <c>aspire deploy</c> runs, in a
/// resource group they ask for. When Deployify deploys to Azure Container Apps it creates those resources, so
/// Aspire's steps are taken out of <c>deploy</c>: otherwise each resource would be made twice, and paid for twice. The
/// steps still exist, and run when they are asked for by name.
/// </summary>
internal static class DeployifyAzureSteps
{
    public static async Task DetachAsync(PipelineConfigurationContext context, DeployifyEnvironmentResource resource)
    {
        var steps = context.Steps.Where(s => s.RequiredBySteps.Contains(WellKnownPipelineSteps.Deploy) &&
                                             s.Resource?.GetType().Assembly.GetName().Name?.StartsWith("Aspire.Hosting.Azure", StringComparison.Ordinal) == true).ToList();
        if (steps.Count == 0 || await TargetAsync(context, resource) != DeploymentTargetType.AzureContainerApps)
        {
            return;
        }

        foreach (var step in steps)
        {
            step.RequiredBySteps.RemoveAll(s => s == WellKnownPipelineSteps.Deploy);
        }

        context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeployifyAzureSteps).Namespace!)
            .LogInformation("Deployify creates the Azure resources of this AppHost, so Aspire's own steps for that don't run on deploy.");
    }

    /// <summary>The target Deployify's step will deploy to; null when that step is going to fail anyway, and say why.</summary>
    private static async Task<DeploymentTargetType?> TargetAsync(PipelineConfigurationContext context, DeployifyEnvironmentResource resource)
    {
        try
        {
            var options = DeployifyDeployStep.Resolve(resource.Options, context.Services.GetRequiredService<IConfiguration>().GetSection("Deployify"));
            if (options.Target is { } target)
            {
                return target;
            }

            return DeploymentSessionResolver.FindStateDirectory(options.ProjectPath ?? resource.AppHostDirectory) is { } directory
                ? (await new StateManager(new SecretRegistry()).LoadActiveAsync(directory, options.Environment)).Config.Target
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}
