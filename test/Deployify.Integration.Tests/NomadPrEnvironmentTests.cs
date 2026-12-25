using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Deployify.Target.NomadConsul;
using Shouldly;
using Xunit;

namespace Deployify.Integration.Tests;

/// <summary>
/// PR environments in their base's Nomad namespace, through the real CLI against an in-process fake
/// Nomad, the way the GitHub Action runs them: <c>env add --extends</c>, a deploy, and
/// <c>destroy --auto-approve --volumes</c>.
/// </summary>
public sealed class NomadPrEnvironmentTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] BaseJobs = ["api", "redis", "worker"];

    private readonly FakeNomadServer _nomad = new();
    private readonly TempDir _dir = new();

    public void Dispose()
    {
        _nomad.Dispose();
        _dir.Dispose();
    }

    private async Task ShouldRunAsync(params string[] args)
        => (await CommandRunner.BuildFull().InvokeAsync([.. args, "--project-path", _dir.Path], Ct)).ShouldBe(0, string.Join(' ', args));

    private Task DeployAsync(string env) => ShouldRunAsync("apply", "--env", env, "--auto-approve", "--no-health-gate");

    private async Task WriteProdAsync(string target)
    {
        EnvironmentConfig prod;
        if (target == "Nomad")
        {
            prod = Harness.NomadConfig(address: _nomad.Address);
        }
        else
        {
            prod = new EnvironmentConfig { Target = DeploymentTargetType.NomadConsul, ContainerRegistry = "reg.example.com/app", ImageTag = "v1.0.0" };
            prod.TargetConfig["nomadconsul"] = JsonSerializer.SerializeToElement(
                new NomadConsulTargetConfig { NomadAddress = _nomad.Address }, TargetConfigJsonOptions.Default);
        }

        await Harness.WriteStateAsync(_dir.Path, new DeployifyStateFile { ActiveEnvironment = "prod", Environments = { ["prod"] = prod } }, Ct);
        await Harness.WriteManifestAsync(_dir.Path, ct: Ct);
    }

    [Theory]
    [InlineData("Nomad")]
    [InlineData("NomadConsul")]
    public async Task APrEnvironment_RunsNextToItsBase_AndDestroyingIt_LeavesTheOthersAlone(string target)
    {
        await WriteProdAsync(target);
        await ShouldRunAsync("env", "add", "pr-1", "--extends", "prod");
        await ShouldRunAsync("env", "add", "pr-2", "--extends", "prod");

        await DeployAsync("prod");
        await DeployAsync("pr-1");
        await DeployAsync("pr-2");

        _nomad.Jobs.Keys.Order().ShouldBe(
            BaseJobs.Concat(BaseJobs.Select(j => $"pr-1-{j}")).Concat(BaseJobs.Select(j => $"pr-2-{j}")).Order());
        _nomad.Meta["api"].ShouldNotContainKey(NomadJobNames.PrefixMetaKey);
        _nomad.Meta["pr-1-api"][NomadJobNames.PrefixMetaKey].ShouldBe("pr-1");

        await ShouldRunAsync("destroy", "--env", "pr-1", "--auto-approve", "--volumes");

        _nomad.Purged.Order().ShouldBe(["pr-1-api", "pr-1-redis", "pr-1-worker"]);
        _nomad.Jobs.Keys.Order().ShouldBe(BaseJobs.Concat(BaseJobs.Select(j => $"pr-2-{j}")).Order());
    }

    [Theory]
    [InlineData("Nomad")]
    [InlineData("NomadConsul")]
    public async Task DestroyingTheBase_LeavesItsPrEnvironmentsAlone(string target)
    {
        await WriteProdAsync(target);
        await ShouldRunAsync("env", "add", "pr-1", "--extends", "prod");
        await DeployAsync("prod");
        await DeployAsync("pr-1");

        await ShouldRunAsync("destroy", "--env", "prod", "--auto-approve", "--volumes");

        _nomad.Purged.Order().ShouldBe(BaseJobs);
        _nomad.Jobs.Keys.Order().ShouldBe(["pr-1-api", "pr-1-redis", "pr-1-worker"]);
    }

    [Fact]
    public async Task APrEnvironmentThatSharedItsBasesJobs_NoLongerDestroysThem()
    {
        // Deployed by a release without job prefixes: its state lists api, redis and worker, which are
        // the base's jobs. A CI run after the upgrade adds the environment again, now with a prefix.
        await WriteProdAsync("Nomad");
        await ShouldRunAsync("env", "add", "pr-1", "--extends", "prod");
        await ShouldRunAsync("env", "set", "pr-1", "--nomad-job-prefix", "");
        await DeployAsync("prod");
        await DeployAsync("pr-1");
        _nomad.Jobs.Keys.Order().ShouldBe(BaseJobs);

        await ShouldRunAsync("env", "set", "pr-1", "--nomad-job-prefix", "pr-1");
        await ShouldRunAsync("destroy", "--env", "pr-1", "--auto-approve", "--volumes");

        _nomad.Purged.ShouldBeEmpty();
        _nomad.Jobs.Keys.Order().ShouldBe(BaseJobs);
    }
}
