using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;

namespace Deployify.Target.Host;

/// <summary>
/// Run-once jobs on the host target: the job's package (published like a service's) goes to the
/// first host in <see cref="HostTargetConfig.Hosts"/> and its app runs there once, in the
/// foreground, with the variables a service of that name would get. No systemd unit or Windows
/// service is installed. On Linux it runs as the deploy user; on Windows as the account of the
/// PowerShell session, not host.serviceAccount.
/// </summary>
public sealed partial class HostDeploymentTarget : IJobTarget
{
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var host = GetConfig(request.Config);
        var drivers = Drivers(host);
        var service = (await ServicesAsync(request.Manifest, request.Config, request.OutputDirectory, ct))
            .FirstOrDefault(s => s.Service == request.Job);
        if (service is null)
        {
            return JobRunResult.Failed("the host target runs .NET projects only, and this job isn't one");
        }

        if (drivers.Count == 0)
        {
            return JobRunResult.Failed("host.hosts lists no hosts");
        }

        var driver = drivers[0];
        if (await driver.UnavailableReasonAsync(ct) is { } reason)
        {
            return JobRunResult.Failed(reason);
        }

        HostRunResult result;
        try
        {
            var release = Release(service, host, request.OutputDirectory);

            // A service of this name (from when the job ran as one) would keep running it.
            foreach (var d in drivers)
            {
                if ((await d.ListAsync(ct)).Any(l => !l.IsJob && l.Name == service.Name && l.Environment == service.Environment))
                {
                    foreach (var line in await d.DeleteAsync(ServiceRef.Of(service), ct))
                    {
                        request.OnProgress?.Invoke($"{d.Where}: removed {line} from when it ran as a service");
                    }
                }
            }

            request.OnProgress?.Invoke($"running release {release.Release} on {driver.Where}");
            result = await driver.RunOnceAsync(release, request.Timeout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NotSupportedException)
        {
            return JobRunResult.Failed(ex.Message);
        }

        var where = $"{service.Name} on {driver.Where}";
        return result switch
        {
            { ExitCode: 0 } => JobRunResult.Succeeded(where),
            { TimedOut: true } => JobRunResult.Failed(
                $"still running after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min; it was stopped",
                where, result.Output),
            { ExitCode: { } code } => JobRunResult.Failed($"exited with code {code.ToString(CultureInfo.InvariantCulture)}", where, result.Output),
            _ => JobRunResult.Failed("it ended without an exit code", where, result.Output)
        };
    }
}
