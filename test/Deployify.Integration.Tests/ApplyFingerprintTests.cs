using System;
using System.CommandLine;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Commands;
using Deployify.Core.Deployments;
using Shouldly;
using Spectre.Console;
using Xunit;

namespace Deployify.Integration.Tests;

/// <summary>
/// apply --expect-fingerprint holds a run to the plan it was previewed with: the control plane
/// passes the fingerprint of the plan its approvers saw.
/// </summary>
[Collection(nameof(ConsoleOutput))]
public sealed class ApplyFingerprintTests : IDisposable
{
    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IAnsiConsole _original = AnsiConsole.Console;
    private readonly StringWriter _out = new();
    private readonly TempDir _dir = new();

    public ApplyFingerprintTests() => AnsiConsole.Console = PlainConsole.Create(_out, width: 300);

    public void Dispose()
    {
        AnsiConsole.Console = _original;
        _dir.Dispose();
    }

    private static async Task<int> RunAsync(params string[] args)
        => await DeployifyCli.CreateRootCommand().Parse(args)
            .InvokeAsync(new InvocationConfiguration { Output = new StringWriter(), Error = new StringWriter() }, Ct);

    private async Task<string> PlanFingerprintAsync()
    {
        var stdout = new StringWriter();
        var code = await DeployifyCli.CreateRootCommand().Parse(["plan", "--project-path", _dir.Path, "--output", "json"])
            .InvokeAsync(new InvocationConfiguration { Output = stdout, Error = new StringWriter() }, Ct);
        code.ShouldBe(0);
        using var doc = JsonDocument.Parse(stdout.ToString());
        return doc.RootElement.GetProperty("result").GetProperty("fingerprint").GetString()!;
    }

    private async Task WriteAppAsync()
    {
        await Harness.WriteNomadStateAsync(_dir.Path, address: "http://127.0.0.1:1", ct: Ct);
        await Harness.WriteManifestAsync(_dir.Path, ct: Ct);
    }

    [Fact]
    public async Task WithThePreviewedFingerprint_ApplyRuns()
    {
        await WriteAppAsync();
        var fingerprint = await PlanFingerprintAsync();
        DeploymentFingerprint.IsFingerprint(fingerprint).ShouldBeTrue();

        (await RunAsync("apply", "--project-path", _dir.Path, "--dry-run", "--expect-fingerprint", fingerprint)).ShouldBe(0, _out.ToString());
        _out.ToString().ShouldNotContain("changed since it was previewed");
    }

    [Fact]
    public async Task AfterTheSettingsChanged_ApplyRefuses_BeforeDoingAnything()
    {
        await WriteAppAsync();
        var fingerprint = await PlanFingerprintAsync();
        await Harness.WriteNomadStateAsync(_dir.Path, address: "http://127.0.0.1:1", ns: "shop", ct: Ct);

        (await RunAsync("apply", "--project-path", _dir.Path, "--dry-run", "--expect-fingerprint", fingerprint)).ShouldBe(1);

        _out.ToString().ShouldContain("What apply would deploy to local");
        _out.ToString().ShouldContain("changed since it was previewed");
        _out.ToString().ShouldNotContain("Deployify Plan");
    }

    [Fact]
    public async Task SomethingThatIsntAFingerprint_IsRefused()
    {
        await WriteAppAsync();

        (await RunAsync("apply", "--project-path", _dir.Path, "--dry-run", "--expect-fingerprint", "abc")).ShouldBe(1);

        _out.ToString().ShouldContain("isn't a fingerprint");
    }
}
