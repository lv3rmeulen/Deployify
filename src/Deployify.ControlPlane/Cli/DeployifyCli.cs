using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Cli;

/// <summary>What a CLI command printed and how it exited.</summary>
public sealed record CliResult(int ExitCode, string Stdout, string Stderr)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>One line a CLI command printed.</summary>
public readonly record struct CliLine(string Text, bool IsError);

/// <summary>
/// Runs the Deployify CLI. Everything that touches a target (previews, promotions, deploys,
/// rollbacks, drift checks) goes through the CLI, so the control plane does exactly what a person
/// or a pipeline would, with the same locks, checks and release records.
/// </summary>
public interface IDeployifyCli
{
    /// <param name="args">The command and its arguments, e.g. <c>["apply", "--env", "prod"]</c>.</param>
    /// <param name="environment">Extra environment variables for the process.</param>
    /// <param name="onLine">Called for each line of output as it is printed.</param>
    Task<CliResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment = null,
        Action<CliLine>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>The command line as it would be shown to a person.</summary>
    string Describe(IReadOnlyList<string> args);
}

public sealed class DeployifyCli(IOptions<ControlPlaneOptions> options, EnvironmentDirectory directory) : IDeployifyCli
{
    public string Describe(IReadOnlyList<string> args) => "deployify " + string.Join(' ', args.Select(Quote));

    public async Task<CliResult> RunAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? environment = null,
        Action<CliLine>? onLine = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var o = options.Value;
        var start = new ProcessStartInfo(o.Cli)
        {
            WorkingDirectory = directory.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in o.CliArgs.Concat(args))
        {
            start.ArgumentList.Add(arg);
        }

        // Plain text: the output is shown in a browser and stored with the request.
        start.Environment["NO_COLOR"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }

        return await RunProcessAsync(start, onLine, timeout ?? o.CommandTimeout, ct);
    }

    /// <summary>Runs <paramref name="start"/> to completion, streaming its output a line at a time.</summary>
    internal static async Task<CliResult> RunProcessAsync(ProcessStartInfo start, Action<CliLine>? onLine, TimeSpan timeout,
        CancellationToken ct)
    {
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var gate = new object();

        void Receive(string? data, bool isError)
        {
            if (data is null)
            {
                return;
            }

            lock (gate)
            {
                (isError ? stderr : stdout).AppendLine(data);
                onLine?.Invoke(new CliLine(data, isError));
            }
        }

        process.OutputDataReceived += (_, e) => Receive(e.Data, false);
        process.ErrorDataReceived += (_, e) => Receive(e.Data, true);

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            return new CliResult(127, "", $"Could not start '{start.FileName}': {ex.Message}. " +
                                           "Install the Deployify CLI or set ControlPlane:Cli.");
        }

        // Nothing is typed into a prompt: a command that would ask fails instead of hanging.
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                return new CliResult(124, stdout.ToString(), stderr + $"Stopped after {timeout}.{Environment.NewLine}");
            }
        }

        // WaitForExitAsync returns once the output streams are drained too.
        lock (gate)
        {
            return new CliResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
    }

    private static string Quote(string arg) => arg.Length > 0 && !arg.Any(char.IsWhiteSpace) ? arg : $"\"{arg}\"";
}

/// <summary>The working directory the CLI runs in, resolved once.</summary>
public sealed class EnvironmentDirectory(IOptions<ControlPlaneOptions> options)
{
    public string Path => System.IO.Path.GetFullPath(options.Value.WorkingDirectory);
}
