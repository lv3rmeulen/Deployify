using System;
using System.CommandLine;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.State;
using Shouldly;
using Xunit;

namespace Deployify.Integration.Tests;

/// <summary>
/// Environments with a Ttl, through the real CLI against an in-process fake Nomad: a deploy
/// records when it ran, and <c>env expire</c> destroys the ones whose time is up, including a PR
/// environment the state file on disk doesn't list.
/// </summary>
public sealed class EnvExpireTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeNomadServer _nomad = new();
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _nomad.Dispose();
        _dir.Dispose();
    }

    private Task<int> RunAsync(params string[] args)
        => CommandRunner.BuildFull().InvokeAsync([.. args, "--project-path", _dir.Path], Ct);

    /// <summary>prod, an abstract preview with a Ttl, and (optionally) pr-1 extending it, as the GitHub Action adds it.</summary>
    private async Task WriteStateAsync(string? ttl = "1h", bool withPr = true, bool protectedPreview = false, string? prodTtl = null)
    {
        var preview = Harness.NomadConfig(address: _nomad.Address);
        preview.Abstract = true;
        preview.Ttl = ttl;
        preview.Protected = protectedPreview;
        var state = new DeployifyStateFile
        {
            ActiveEnvironment = "prod",
            Environments =
            {
                ["prod"] = Prod(prodTtl),
                ["preview"] = preview
            }
        };
        if (withPr)
        {
            state.Environments["pr-1"] = Deployify.Core.Services.StateManager.CreateExtending(preview, "preview");
        }

        await Harness.WriteStateAsync(_dir.Path, state, Ct);
        await Harness.WriteManifestAsync(_dir.Path, ct: Ct);
    }

    private EnvironmentConfig Prod(string? ttl)
    {
        var prod = Harness.NomadConfig(address: _nomad.Address);
        prod.Ttl = ttl;
        return prod;
    }

    private async Task<ExpiryRecord?> RecordAsync(string env)
    {
        await using var s = new StateSession(_dir.Path, env, null);
        return await s.Backend.ReadAsync(EnvironmentExpiry.Key(s), Ct) is { } blob
            ? JsonSerializer.Deserialize<ExpiryRecord>(blob.Data)
            : null;
    }

    /// <summary>Moves the last deploy back by <paramref name="age"/>.</summary>
    private async Task AgeAsync(string env, TimeSpan age)
    {
        await using var s = new StateSession(_dir.Path, env, null);
        var record = (await RecordAsync(env))!;
        await s.PutAsync(EnvironmentExpiry.Key(s), _ => JsonSerializer.SerializeToUtf8Bytes(record with { LastDeployAt = record.LastDeployAt - age }), Ct);
    }

    [Fact]
    public async Task ADeploy_RecordsWhenItRan_ForAnEnvironmentWithATtl_Only()
    {
        await WriteStateAsync();

        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        (await RunAsync("apply", "--env", "prod", "--auto-approve", "--no-health-gate")).ShouldBe(0);

        var record = (await RecordAsync("pr-1")).ShouldNotBeNull();
        record.Extends.ShouldBe("preview");
        record.LastDeployAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
        (await RecordAsync("prod")).ShouldBeNull();
    }

    [Fact]
    public async Task Expire_DestroysAnExpiredPrEnvironment_ThatTheStateFileNoLongerLists()
    {
        await WriteStateAsync();
        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        _nomad.Jobs.ShouldNotBeEmpty();
        await AgeAsync("pr-1", TimeSpan.FromHours(2));
        await WriteStateAsync(withPr: false); // a fresh checkout: pr-1 only lives in the state backend

        (await RunAsync("env", "expire", "--dry-run")).ShouldBe(0);
        _nomad.Purged.ShouldBeEmpty();

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        _nomad.Jobs.ShouldBeEmpty();
        (await RecordAsync("pr-1")).ShouldBeNull();
        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0); // nothing left
    }

    [Fact]
    public async Task Expire_LeavesAnEnvironmentWhoseTtlHasntRunOut()
    {
        await WriteStateAsync(ttl: "3d");
        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        await AgeAsync("pr-1", TimeSpan.FromDays(2));

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        _nomad.Purged.ShouldBeEmpty();
        (await RecordAsync("pr-1")).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("never", false)]
    [InlineData("1h", true)]
    public async Task Expire_ReadsTheTtlFromTheSettingsNow_AndSkipsProtectedOnes(string ttl, bool protectedPreview)
    {
        await WriteStateAsync();
        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        await AgeAsync("pr-1", TimeSpan.FromDays(30));

        // The Ttl was turned off since, or the environment protected: either way it stays. Another
        // environment with a Ttl keeps the backend in the scan.
        await WriteStateAsync(ttl: ttl, protectedPreview: protectedPreview, prodTtl: "30d");

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        _nomad.Purged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnInvalidTtl_StopsTheDeploy()
    {
        await WriteStateAsync(ttl: "soon");

        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldNotBe(0);

        _nomad.Jobs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("90m", 90)]
    [InlineData("72h", 72 * 60)]
    [InlineData("7d", 7 * 24 * 60)]
    [InlineData("2W", 14 * 24 * 60)]
    public void Ttl_IsAWholeNumberWithAUnit(string text, int minutes)
    {
        EnvironmentExpiry.TryParseTtl(text, out var ttl, out _).ShouldBeTrue();
        ttl.ShouldBe(TimeSpan.FromMinutes(minutes));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("never")]
    public void Ttl_None(string? text)
    {
        EnvironmentExpiry.TryParseTtl(text, out var ttl, out _).ShouldBeTrue();
        ttl.ShouldBeNull();
    }

    [Theory]
    [InlineData("72")]
    [InlineData("1.5d")]
    [InlineData("0h")]
    [InlineData("-1d")]
    [InlineData("3 days")]
    public void Ttl_Invalid(string text)
        => EnvironmentExpiry.TryParseTtl(text, out _, out var error).ShouldBeFalse(error);
}
