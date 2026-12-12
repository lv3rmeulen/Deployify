using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.FileTransfer;
using Deployify.Core.Interfaces;
using Deployify.Core.Services;

namespace Deployify.Target.Iis;

/// <summary>
/// Run-once jobs on the IIS target: the job's package (published like a site's) goes to the
/// server and its app runs there once, in the foreground, with the variables and secrets a site
/// of that name would get. No site or app pool is created. It runs as the account of the
/// PowerShell session, not the app pool identity.
/// </summary>
public sealed partial class IisDeploymentTarget : IJobTarget
{
    public async Task<JobRunResult> RunJobAsync(JobRunRequest request, CancellationToken ct = default)
    {
        var iis = GetConfig(request.Config);
        var remote = Remote(iis);
        var site = (await SitesAsync(request.Manifest, request.Config, request.OutputDirectory, ct)).FirstOrDefault(s => s.Service == request.Job);
        if (site is null)
        {
            return JobRunResult.Failed("IIS runs .NET projects only, and this job isn't one");
        }

        if (await remote.UnavailableReasonAsync(ct) is { } reason)
        {
            return JobRunResult.Failed(reason);
        }

        var packageDir = IisPublisher.PackageDirectory(request.OutputDirectory, site.Service);
        var packageHash = IisPublisher.ReadPackageHash(request.OutputDirectory, site.Service);
        if (packageHash is null)
        {
            return JobRunResult.Failed($"No published package in {packageDir}. Run 'deployify publish' first.");
        }

        JsonElement result;
        var fingerprint = Fingerprint(site, packageHash);
        var release = ReleaseName(site, fingerprint);
        try
        {
            // The site of this name (from when the job ran as one) would keep running it.
            if ((await ListLiveAsync(iis, ct)).Any(l => l.Service == site.Service && l.Environment == request.Config.Name))
            {
                await DeleteServiceAsync(request.Config, site.Service, new DeleteOptions(), ct);
                request.OnProgress?.Invoke($"removed IIS site {site.SiteName} from when it ran as a site");
            }

            var payload = new JsonObject
            {
                ["site"] = SitePayload(site, fingerprint, release),
                ["secrets"] = new JsonObject(site.SecretEnv
                    .Select(kv => System.Collections.Generic.KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value.ToString())))),
                ["packagePath"] = Path.GetFullPath(packageDir),
                ["timeoutSeconds"] = (long)Math.Ceiling(request.Timeout.TotalSeconds)
            };

            if (remote.Transfer is { } transfer)
            {
                var prepared = await remote.RunAsync("Prepare", payload, sensitive: true, ct);
                var uploaded = false;
                if (Flag(prepared, "needsCopy"))
                {
                    var incoming = prepared.TryGetProperty("incoming", out var i) && i.ValueKind == JsonValueKind.String
                        ? i.GetString()!
                        : throw new InvalidOperationException($"{remote.Where} gave no upload path.");
                    var zip = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(packageDir))!, $"package-{packageHash[..12]}.zip");
                    await transfer.UploadAsync(await PackageArchives.EnsureAsync(packageDir, zip, ct), incoming, ct);
                    uploaded = true;
                }

                payload["externalCopy"] = true;
                payload["uploaded"] = uploaded;
            }

            request.OnProgress?.Invoke($"running release {release} on {remote.Where}");
            // The job's own timeout ends it; the session gets a minute more to report back.
            result = await remote.RunAsync("Run", payload, sensitive: true, ct, request.Timeout + TimeSpan.FromMinutes(1));
        }
        catch (InvalidOperationException ex)
        {
            return JobRunResult.Failed(ex.Message);
        }

        var where = $"{site.Service} on {remote.Where}";
        int? code = result.TryGetProperty("exitCode", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
        var output = result.TryGetProperty("output", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        if (code == 0)
        {
            return JobRunResult.Succeeded(where);
        }

        return Flag(result, "timedOut")
            ? JobRunResult.Failed($"still running after {request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min; it was stopped", where, output)
            : JobRunResult.Failed(code is { } exit ? $"exited with code {exit.ToString(CultureInfo.InvariantCulture)}" : "it ended without an exit code", where, output);
    }
}
