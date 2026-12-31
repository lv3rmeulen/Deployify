using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// Run-once jobs on Azure Container Apps: a Container Apps job of the job's name in the same
/// environment (so it reaches the apps by name), started by hand on every apply. Its container,
/// secrets (Key Vault included), registry and identity are what an app of that name would get.
/// </summary>
public sealed partial class AcaDeploymentTarget : IJobTarget
{
    /// <summary>Waits between looks at a running execution. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> JobPollDelay { get; init; } = Task.Delay;

    internal static readonly TimeSpan JobPollInterval = TimeSpan.FromSeconds(10);

    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var cfg = GetConfig(request.Config);
        if (string.IsNullOrWhiteSpace(cfg.SubscriptionId))
        {
            cfg.SubscriptionId = await Client(cfg).GetCurrentSubscriptionAsync(ct) ?? string.Empty;
        }

        var app = (await _generator.GenerateAsync(request.Manifest, request.Config, cfg, ct)).FirstOrDefault(a => a.Name == request.Job);
        if (app is null)
        {
            return JobRunResult.Failed("not a Container App in this manifest");
        }

        var client = Client(cfg);
        string execution;
        try
        {
            var spec = await _generator.WriteJobSpecAsync(app, request.Config, cfg, Path.Combine(request.OutputDirectory, "jobs"),
                request.Timeout, ct);

            // Before anything changes: the app and the job of this name must be this environment's, if they exist.
            var service = (await client.ListAppsAsync(ct)).FirstOrDefault(a => a.Service == app.Name);
            if (service is not null && !AcaOwnership.IsOurs(service.Managed, service.Environment, cfg.DeployifyEnvironment))
            {
                return JobRunResult.Failed(
                    $"a Container App named {client.App(app.Name)} is in {cfg.ResourceGroup}, and it isn't one this environment " +
                    $"deployed ({Owner(service.Managed, service.Environment)}). A job of the same name would replace it. Remove " +
                    "it yourself if it is no longer needed, or set appPrefix so this environment's names differ.");
            }

            var job = await client.GetJobOwnershipAsync(app.Name, ct);
            if (job.Exists && !AcaOwnership.IsOurs(job.Managed, job.Environment, cfg.DeployifyEnvironment))
            {
                return JobRunResult.Failed(
                    $"a Container Apps job named {client.App(app.Name)} is in {cfg.ResourceGroup}, and it isn't one this " +
                    $"environment created ({Owner(job.Managed, job.Environment)}). Remove it yourself if it is no longer " +
                    "needed, or set appPrefix so this environment's names differ.");
            }

            await EnsureEnvironmentAsync(cfg, client, ct);
            await EnsureVolumesAsync(app, cfg, client, ct);
            await SyncSecretsAsync(app, request.Config, cfg, KeyVaultClientFactory(cfg.SubscriptionId), ct);

            // This environment's app of this name (from when the job ran as a service) would keep running it.
            if (service is not null)
            {
                await client.DeleteAppAsync(app.Name, ct);
                request.OnProgress?.Invoke($"removed Container App {app.Name} from when it ran as a service");
            }

            var granted = await EnsureSystemIdentityAsync(app, request.Config, cfg, client, spec, job: true, ct);
            await DeployGrantedAsync(app.Name, granted, () => client.DeployJobAsync(spec, app.Name, ct), ct);
            execution = await client.StartJobAsync(app.Name, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        request.OnProgress?.Invoke($"started execution {execution}");

        // Container Apps stops the replica itself at replicaTimeout; this is the backstop.
        var deadline = DateTimeOffset.UtcNow + request.Timeout + TimeSpan.FromMinutes(2);
        var watch = new JobRunWatch(request, JobRunWatch.CloudLostAfter);
        while (true)
        {
            var status = await watch.LookAsync(() => client.GetJobExecutionStatusAsync(app.Name, execution, ct), ct);
            switch (status)
            {
                case "Succeeded":
                    return JobRunResult.Succeeded(execution);
                case "Failed" or "Degraded" or "Stopped":
                    return JobRunResult.Failed(
                        $"execution {status.ToLowerInvariant()}; its output is in the environment's Log Analytics workspace " +
                        "(or use 'az containerapp job logs show' from the containerapp extension)",
                        execution);
            }

            if (watch.Lost || DateTimeOffset.UtcNow >= deadline)
            {
                var reason = await watch.GiveUpAsync("Azure no longer knows the execution", $"still {status?.ToLowerInvariant()}",
                    () => client.StopJobExecutionAsync(app.Name, execution, CancellationToken.None));
                return JobRunResult.Failed(reason, execution);
            }

            await JobPollDelay(JobPollInterval, ct);
        }
    }

    private static string Owner(bool managed, string? environment)
        => !managed ? "it has no deployify-managed-by tag" : $"it belongs to the Deployify environment '{environment}'";
}
