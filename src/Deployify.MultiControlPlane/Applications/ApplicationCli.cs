using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Deployify.ControlPlane.Options;
using Deployify.MultiControlPlane.Options;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>
/// Runs the Deployify CLI for one application: in its directory and with its own environment
/// variables. This app's settings, which hold every application's credentials, are kept out of the
/// process when they came in as environment variables.
/// </summary>
public sealed class ApplicationCli(ControlPlaneOptions settings, IReadOnlyDictionary<string, string> variables) : IDeployifyCli
{
    public string Describe(IReadOnlyList<string> args)
        => "deployify " + string.Join(' ', args.Select(a => a.Length > 0 && !a.Any(char.IsWhiteSpace) ? a : $"\"{a}\""));

    public Task<CliResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment = null,
        Action<CliLine>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
        => DeployifyCli.RunProcessAsync(StartInfo(args, environment), onLine, timeout ?? settings.CommandTimeout, ct);

    internal ProcessStartInfo StartInfo(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment)
    {
        var start = new ProcessStartInfo(settings.Cli)
        {
            WorkingDirectory = settings.WorkingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in settings.CliArgs.Concat(args))
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var name in start.Environment.Keys.Where(IsOwnSetting).ToList())
        {
            start.Environment.Remove(name);
        }

        // Plain text: the output is shown in a browser and stored with the request.
        start.Environment["NO_COLOR"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        foreach (var (name, value) in variables)
        {
            start.Environment[name] = value;
        }

        // Last, so an application's settings can't change who a release record says asked for it.
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        return start;
    }

    private static bool IsOwnSetting(string name)
        => name.StartsWith(MultiControlPlaneOptions.Section + "__", StringComparison.OrdinalIgnoreCase) ||
           name.StartsWith(MultiControlPlaneOptions.Section + ":", StringComparison.OrdinalIgnoreCase);
}
