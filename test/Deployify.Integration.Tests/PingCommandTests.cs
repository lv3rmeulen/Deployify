using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using Spectre.Console;
using Xunit;

namespace Deployify.Integration.Tests;

/// <summary><c>deployify ping</c> checks the connection to the target, and nothing else (#78).</summary>
[Collection(nameof(ConsoleOutput))]
public sealed class PingCommandTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAnsiConsole _original = AnsiConsole.Console;
    private readonly StringWriter _out = new();
    private readonly TempDir _dir = new();

    public PingCommandTests() => AnsiConsole.Console = PlainConsole.Create(_out, width: 300);

    public void Dispose()
    {
        AnsiConsole.Console = _original;
        _dir.Dispose();
    }

    private Task<int> PingAsync(params string[] args)
        => CommandRunner.BuildFull().InvokeAsync(["ping", "--project-path", _dir.Path, .. args], Ct);

    /// <summary>No manifest and no AppHost: a server can be checked before there is anything to deploy.</summary>
    [Fact]
    public async Task ATargetThatAnswers_IsReachable_WithoutAnAppHost()
    {
        using var nomad = new FakeNomadServer();
        await Harness.WriteNomadStateAsync(_dir.Path, address: nomad.Address, ct: Ct);

        (await PingAsync()).ShouldBe(0);

        _out.ToString().ShouldContain("can be reached.");
        Directory.Exists(Path.Combine(_dir.Path, "deployify-output")).ShouldBeFalse("ping generates nothing");
    }

    [Fact]
    public async Task ATargetThatDoesntAnswer_Fails_WithTheReason()
    {
        await Harness.WriteNomadStateAsync(_dir.Path, address: "http://127.0.0.1:19999", ct: Ct);

        (await PingAsync()).ShouldBe(1);

        _out.ToString().ShouldContain("can't be reached: Cannot reach Nomad at http://127.0.0.1:19999");
    }

    [Fact]
    public async Task AnEnvironmentThatDoesntExist_Fails()
    {
        await Harness.WriteNomadStateAsync(_dir.Path, ct: Ct);

        (await PingAsync("--env", "ghost")).ShouldBe(1);
    }

    /// <summary>A target can refuse its settings before it connects; that is a reason like any other, not a crash.</summary>
    [Fact]
    public async Task SettingsTheTargetRefuses_AreTheReason()
    {
        await Harness.WriteComposeStateAsync(_dir.Path, ct: Ct);
        var state = Path.Combine(_dir.Path, "deployify-state.json");
        var text = await File.ReadAllTextAsync(state, Ct);
        var edited = System.Text.RegularExpressions.Regex.Replace(text, "(\"projectName\"\\s*:\\s*)\"[^\"]*\"", "$1\"Not Valid\"",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        edited.ShouldNotBe(text);
        await File.WriteAllTextAsync(state, edited, Ct);

        (await PingAsync()).ShouldBe(1);

        _out.ToString().ShouldContain("can't be reached: ");
    }
}
