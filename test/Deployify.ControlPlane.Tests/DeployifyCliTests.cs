using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using Deployify.ControlPlane.Cli;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

/// <summary>The process runner, with the dotnet host as the program: it is there wherever the tests run.</summary>
public sealed class DeployifyCliTests
{
    private static ProcessStartInfo Dotnet(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath?.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) == true ||
                                         Environment.ProcessPath?.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase) == true
            ? Environment.ProcessPath
            : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    [Fact]
    public async Task Streams_the_output_and_returns_the_exit_code()
    {
        var lines = new List<CliLine>();

        var result = await DeployifyCli.RunProcessAsync(Dotnet("--version"), lines.Add, TimeSpan.FromMinutes(1),
            TestContext.Current.CancellationToken);

        result.ExitCode.ShouldBe(0);
        result.Stdout.Trim().ShouldNotBeEmpty();
        lines.ShouldContain(l => !l.IsError && l.Text.Trim().Length > 0);
    }

    [Fact]
    public async Task A_failing_command_returns_its_exit_code()
    {
        var result = await DeployifyCli.RunProcessAsync(Dotnet("no-such-command-for-deployify"), null, TimeSpan.FromMinutes(1),
            TestContext.Current.CancellationToken);

        result.ExitCode.ShouldNotBe(0);
    }

    [Fact]
    public async Task A_missing_program_says_how_to_fix_it()
    {
        var start = Dotnet();
        start.FileName = "deployify-not-installed-" + Guid.NewGuid().ToString("N")[..6];

        var result = await DeployifyCli.RunProcessAsync(start, null, TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        result.ExitCode.ShouldBe(127);
        result.Stderr.ShouldContain("ControlPlane:Cli");
    }
}
