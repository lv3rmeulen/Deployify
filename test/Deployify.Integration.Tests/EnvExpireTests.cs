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

    /// <summary>
    /// prod, an abstract preview with a Ttl, (optionally) pr-1 extending it, as the GitHub Action
    /// adds it, and (optionally) a long-lived staging that extends preview too.
    /// </summary>
    private async Task WriteStateAsync(
        string? ttl = "1h", bool withPr = true, bool protectedPreview = false, string? prodTtl = null,
        bool withStaging = false, string? stagingTtl = null)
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
            state.Environments["pr-1"] = Deployify.Core.Services.StateManager.CreateExtending(preview, "preview", "pr-1");
        }

        if (withStaging)
        {
            var staging = Deployify.Core.Services.StateManager.CreateExtending(preview, "preview", "staging");
            if (stagingTtl is not null)
            {
                staging.Ttl = stagingTtl;
            }

            state.Environments["staging"] = staging;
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
        await WriteStateAsync(ttl: ttl, withPr: false, protectedPreview: protectedPreview, prodTtl: "30d");

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        _nomad.Purged.ShouldBeEmpty();
    }

    [Fact]
    public async Task Expire_KeepsAListedEnvironment_ThatOnlyInheritsItsTtl()
    {
        // staging extends the base PR environments extend: it inherits the Ttl, but it is listed
        // in the state file, so the inherited Ttl doesn't expire it. pr-1, which isn't, expires.
        await WriteStateAsync(withStaging: true);
        (await RunAsync("apply", "--env", "staging", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        (await RunAsync("apply", "--env", "pr-1", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        await AgeAsync("staging", TimeSpan.FromDays(30));
        await AgeAsync("pr-1", TimeSpan.FromDays(30));
        await WriteStateAsync(withPr: false, withStaging: true);

        var candidates = await Deployify.Commands.EnvExpireCommand.FindAsync(
            await new Deployify.Core.Services.StateManager().LoadFileAsync(_dir.Path, Ct), _dir.Path, null, Ct);
        candidates.Single(c => c.Environment == "staging").Skip.ShouldNotBeNull().ShouldContain("inherited from 'preview'");
        candidates.Single(c => c.Environment == "pr-1").Expired(DateTimeOffset.UtcNow).ShouldBeTrue();

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        (await RecordAsync("pr-1")).ShouldBeNull();
        (await RecordAsync("staging")).ShouldNotBeNull(); // destroy would have removed it
    }

    [Fact]
    public async Task Expire_DestroysAListedEnvironment_ThatSetsItsOwnTtl()
    {
        await WriteStateAsync(withPr: false, withStaging: true, stagingTtl: "30m");
        (await RunAsync("apply", "--env", "staging", "--auto-approve", "--no-health-gate")).ShouldBe(0);
        await AgeAsync("staging", TimeSpan.FromHours(1));

        (await RunAsync("env", "expire", "--auto-approve")).ShouldBe(0);

        _nomad.Jobs.ShouldBeEmpty();
        (await RecordAsync("staging")).ShouldBeNull();
    }

    [Theory]
    [InlineData("""{ "extends": "preview" }""", false)]
    [InlineData("""{ "extends": "preview", "ttl": "1h" }""", true)] // the same value as the base still counts
    [InlineData("""{ "extends": "preview", "TTL": "2d" }""", true)]
    public void A_ttl_counts_as_the_environments_own_only_when_its_layer_sets_it(string staging, bool own)
    {
        var json = $$"""
            {
              "activeEnvironment": "staging",
              "environments": {
                "preview": { "abstract": true, "target": "Nomad", "ttl": "1h" },
                "staging": {{staging}}
              }
            }
            """;
        var file = Deployify.Core.Services.StateManager.Read(System.Text.Encoding.UTF8.GetBytes(json), "deployify-state.json");

        EnvironmentExpiry.SetsOwnTtl(file.Environments["staging"]).ShouldBe(own);
        EnvironmentExpiry.SetsOwnTtl(file.Environments["preview"]).ShouldBeTrue();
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
