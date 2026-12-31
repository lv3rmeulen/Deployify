using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// A revision that scaled to zero may never have started a replica, so the health gate wants to see one
/// run: an app that may scale to zero goes out with one replica, and with its own spec once the rollout
/// succeeded.
/// </summary>
public sealed class AcaScaleToZeroTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AcaRevisionStatus Revision(string running, int replicas)
        => new(true, "Provisioned", running, "None", replicas, null);

    private static readonly AcaAppStatus Ready = new("api--v2", "api--v2");

    [Fact]
    public void JustDeployed_ScaledToZero_IsNotHealthyYet()
        => AcaRolloutHealth.Evaluate(Ready, Revision("ScaledToZero", 0), "api--v2", mustRun: true)
            .State.ShouldBe(HealthState.Progressing);

    [Fact]
    public void JustDeployed_RunningWithoutReplicas_IsNotHealthyYet()
        => AcaRolloutHealth.Evaluate(Ready, Revision("Running", 0), "api--v2", mustRun: true)
            .State.ShouldBe(HealthState.Progressing);

    [Fact]
    public void JustDeployed_RunningAReplica_IsHealthy()
        => AcaRolloutHealth.Evaluate(Ready, Revision("Running", 1), "api--v2", mustRun: true)
            .State.ShouldBe(HealthState.Healthy);

    [Fact]
    public void RestoredRevision_ScaledToZero_IsHealthy()
        => AcaRolloutHealth.Evaluate(Ready, Revision("ScaledToZero", 0), "api--v2")
            .State.ShouldBe(HealthState.Healthy);

    [Fact]
    public void Candidate_ScaledToZero_IsNotHealthyYet()
        => AcaRolloutHealth.EvaluateCandidate(new AcaAppStatus("api--v2", "api--v1"), Revision("ScaledToZero", 0), "api--v2")
            .State.ShouldBe(HealthState.Progressing);

    [Fact]
    public async Task CandidateSpec_KeepsAReplica_WhenAsked()
    {
        using var dir = new AcaFixtures.TempDir();
        var spec = Path.Combine(dir.Path, "api.containerapp.json");
        await File.WriteAllTextAsync(spec,
            """{"properties":{"configuration":{"ingress":{}},"template":{"scale":{"minReplicas":0,"maxReplicas":3}}}}""", Ct);

        var path = await AcaDeploymentTarget.WriteCandidateSpecAsync(spec, "api", "api--v1", Ct, keepReplica: true);
        try
        {
            var scale = JsonNode.Parse(await File.ReadAllTextAsync(path, Ct))!["properties"]!["template"]!["scale"]!;
            ((int)scale["minReplicas"]!).ShouldBe(1);
            ((int)scale["maxReplicas"]!).ShouldBe(3);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>A fake Azure that makes a new revision for each deploy and keeps the spec each deploy sends.</summary>
    private sealed class Azure
    {
        private int _revision = 1;

        public FakeProcessRunner Runner { get; }

        public List<JsonObject> Deployed { get; } = [];

        public string Latest => $"myapp--v{_revision}";

        public string RunningState { get; set; } = "Running";

        public int Replicas { get; set; } = 1;

        public Azure()
        {
            Runner = new FakeProcessRunner()
                .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
                .When(s => s.Args.Count > 1 && s.Args[0] == "containerapp" && s.Args[1] == "show", _ => new ProcessResult(0, App(), ""))
                .When(s => s.Args.Contains("revision") && s.Args.Contains("show"), _ => new ProcessResult(0, new JsonObject
                {
                    ["properties"] = new JsonObject
                    {
                        ["active"] = true, ["provisioningState"] = "Provisioned", ["runningState"] = RunningState,
                        ["healthState"] = "Healthy", ["replicas"] = Replicas
                    }
                }.ToJsonString(), ""))
                .When(s => s.Args.Contains("--yaml"), s =>
                {
                    var path = s.Args[s.Args.ToList().IndexOf("--yaml") + 1];
                    Deployed.Add(JsonNode.Parse(File.ReadAllText(path))!.AsObject());
                    _revision++;
                    return new ProcessResult(0, App(), "");
                });
        }

        private string App() => new JsonObject
        {
            ["name"] = "myapp", ["id"] = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/myapp",
            ["properties"] = new JsonObject { ["latestRevisionName"] = Latest, ["latestReadyRevisionName"] = Latest }
        }.ToJsonString();
    }

    private static int MinReplicas(JsonObject spec) => (int)spec["properties"]!["template"]!["scale"]!["minReplicas"]!;

    private static AcaDeploymentTarget Target(Azure azure)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = azure.Runner };

    [Fact]
    public async Task Rolling_DeploysWithAReplica_WaitsForItToRun_ThenLetsTheAppScaleToZero()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();
        var target = Target(azure);
        var manifest = AcaFixtures.SingleService();
        var config = AcaFixtures.AcaConfig();
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(manifest, config, dir.Path, "myapp", Ct);

        applied.Success.ShouldBeTrue();
        MinReplicas(azure.Deployed.ShouldHaveSingleItem()).ShouldBe(1);

        azure.RunningState = "ScaledToZero";
        azure.Replicas = 0;
        (await target.ObserveAsync(config, "myapp", applied.Revision!, Ct)).State.ShouldBe(HealthState.Progressing);
        azure.RunningState = "Running";
        azure.Replicas = 1;
        (await target.ObserveAsync(config, "myapp", applied.Revision!, Ct)).State.ShouldBe(HealthState.Healthy);

        await target.CompleteAsync(manifest, config, dir.Path, Ct);

        azure.Deployed.Count.ShouldBe(2);
        MinReplicas(azure.Deployed[1]).ShouldBe(0);
        azure.Runner.Calls.ShouldNotContain(c => c.Args.Contains("deactivate"));
    }

    [Fact]
    public async Task Rolling_AppThatKeepsAReplica_IsDeployedOnce()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();
        var target = Target(azure);
        var manifest = AcaFixtures.SingleService();
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = System.Text.Json.JsonSerializer.SerializeToElement(new AcaTargetConfig
        {
            SubscriptionId = "sub", ResourceGroup = "test-rg", EnvironmentName = "test-env", Location = "eastus", MinReplicas = 2
        });
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        (await target.ApplyServiceAsync(manifest, config, dir.Path, "myapp", Ct)).Success.ShouldBeTrue();
        await target.CompleteAsync(manifest, config, dir.Path, Ct);

        MinReplicas(azure.Deployed.ShouldHaveSingleItem()).ShouldBe(2);
    }

    [Fact]
    public async Task Canary_CandidateRunsAReplica_AndFinishLetsTheAppScaleToZero()
    {
        using var dir = new AcaFixtures.TempDir();
        var azure = new Azure();
        var target = Target(azure);
        var manifest = AcaFixtures.SingleService();
        var config = AcaFixtures.AcaConfig();
        config.Rollout = new RolloutConfig { Strategy = RolloutStrategyKind.Canary };
        await target.GenerateAsync(manifest, config, dir.Path, Ct);

        var started = await target.StartCandidateAsync(manifest, config, dir.Path, "myapp",
            RolloutStrategies.For(config, "myapp"), new ServiceSnapshot { ServiceName = "myapp", Existed = true, Revision = "myapp--v1" }, Ct);

        started.Success.ShouldBeTrue();
        MinReplicas(azure.Deployed[0]).ShouldBe(1);
        var candidate = started.Revision!;

        var promoted = await target.PromoteAsync(manifest, config, dir.Path, "myapp", candidate, Ct);
        MinReplicas(azure.Deployed[1]).ShouldBe(1);

        await target.FinishAsync(config, "myapp", promoted!, Ct);

        MinReplicas(azure.Deployed[^1]).ShouldBe(0);
        azure.Runner.Calls.ShouldContain(c => c.Args.Contains("deactivate") && c.Args.Contains(promoted!));
        // Nothing left to do at the end of the rollout.
        var deploys = azure.Deployed.Count;
        await target.CompleteAsync(manifest, config, dir.Path, Ct);
        azure.Deployed.Count.ShouldBe(deploys);
    }
}
