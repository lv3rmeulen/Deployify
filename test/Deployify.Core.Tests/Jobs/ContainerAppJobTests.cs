using System.IO;
using System.Linq;
using System.Text.Json;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Jobs;

/// <summary>Aspire's own Container Apps jobs (<c>PublishAsAzureContainerAppJob</c>), which only their Bicep file tells from a service.</summary>
public sealed class ContainerAppJobTests
{
    private const string Schedule = "triggerType: 'Schedule'\n      replicaTimeout: 1800\n      scheduleTriggerConfig: {\n        cronExpression: '0 3 * * *'\n      }";

    /// <summary>As Aspire 17 writes it.</summary>
    private static string Job(string trigger) => $$"""
        param aca_outputs_azure_container_apps_environment_id string

        resource nightly 'Microsoft.App/jobs@2025-07-01' = {
          name: 'nightly'
          properties: {
            configuration: {
              {{trigger}}
            }
            template: {
              containers: [
                {
                  image: 'busybox:1'
                  name: 'nightly'
                }
              ]
            }
          }
        }
        """;

    private static (AspireManifest Manifest, JobPlan Plan) Load(string bicep, EnvironmentConfig? config = null, string more = "")
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "nightly-containerapp.module.bicep"), bicep);
        var manifest = JsonSerializer.Deserialize<AspireManifest>($$"""
            { "resources": {
                "nightly": { "type": "container.v1", "image": "busybox:1",
                  "deployment": { "type": "azure.bicep.v0", "path": "nightly-containerapp.module.bicep", "params": {} } }{{more}} } }
            """)!.WithAzureModules(dir.Path).WithTargetSettings();
        config ??= Config();
        var loaded = manifest.WithInferredReferences().WithJobs(config);
        return (loaded, JobPlan.Build(loaded, config));
    }

    private static EnvironmentConfig Config(ServiceOverride? nightly = null, bool containerApps = true)
    {
        var config = new EnvironmentConfig { Target = containerApps ? DeploymentTargetType.AzureContainerApps : DeploymentTargetType.Kubernetes };
        if (nightly is not null)
        {
            config.ServiceOverrides["nightly"] = nightly;
        }

        return config;
    }

    [Fact]
    public void AScheduledOne_KeepsItsSchedule()
    {
        var (manifest, plan) = Load(Job(Schedule));

        manifest.Resources["nightly"].IsDeployable.ShouldBeFalse();
        plan.Problems.ShouldBeEmpty();
        plan.Scheduled.ShouldHaveSingleItem().Schedule.ShouldBe("0 3 * * *");

        // Read back from state, without the Bicep file.
        var back = JsonSerializer.Deserialize<AspireManifest>(JsonSerializer.Serialize(manifest))!;
        back.WithJobs(Config()).Resources["nightly"].JobSchedule.ShouldBe("0 3 * * *");
    }

    [Fact]
    public void TheEnvironmentAndDeployifysOwnSchedule_GoBeforeIt()
    {
        Load(Job(Schedule), Config(new ServiceOverride { Schedule = "*/5 * * * *" })).Plan.Scheduled.Single().Schedule.ShouldBe("*/5 * * * *");
        Load(Job(Schedule), Config(new ServiceOverride { RunOnce = true })).Plan.Jobs.ShouldHaveSingleItem();
        Load(Job(Schedule), Config(new ServiceOverride { RunOnce = false })).Manifest.Resources["nightly"].IsDeployable.ShouldBeTrue();
        Load(Job(Schedule), more: """, "deployify": { "type": "deployify.v0", "waits": [], "settings": { "schedule": { "nightly": "0 1 * * *" } } }""")
            .Plan.Scheduled.Single().Schedule.ShouldBe("0 1 * * *");
    }

    [Fact]
    public void AScheduleAzureWouldRefuse_IsAProblem_ThatSaysWhereItComesFrom()
        => Load(Job(Schedule.Replace("0 3", "0 25"))).Plan.Problems.ShouldHaveSingleItem().Message.ShouldContain("PublishAsScheduledAzureContainerAppJob in the AppHost");

    [Theory]
    [InlineData("triggerType: 'Manual'", "is started by hand")]
    [InlineData("triggerType: 'Event'", "starts on something else")]
    [InlineData("triggerType: 'Schedule'\n      scheduleTriggerConfig: {\n        cronExpression: cron\n      }", "starts on something else")]
    public void OneThatDeployifyCantStart_StopsTheDeploy_UntilTheEnvironmentSaysWhenItRuns(string trigger, string expected)
    {
        var problem = Load(Job(trigger)).Plan.Problems.ShouldHaveSingleItem();

        problem.Resource.ShouldBe("nightly");
        problem.Message.ShouldContain(expected);
        problem.Message.ShouldContain("serviceOverrides.nightly.runOnce");
        foreach (var choice in new[] { new ServiceOverride { RunOnce = true }, new ServiceOverride { RunOnce = false }, new ServiceOverride { Schedule = "0 3 * * *" } })
        {
            Load(Job(trigger), Config(choice)).Plan.Problems.ShouldBeEmpty();
        }
    }

    [Fact]
    public void OneThatAServiceWaitsFor_RunsOnEveryApply()
    {
        var plan = Load(Job("triggerType: 'Manual'"), more: """
            , "api": { "type": "container.v0", "image": "nginx" },
            "deployify": { "type": "deployify.v0", "waits": [ { "resource": "api", "waitsFor": "nightly", "type": "completion" } ] }
            """).Plan;

        plan.Problems.ShouldBeEmpty();
        plan.Jobs.ShouldHaveSingleItem().Name.ShouldBe("nightly");
    }

    [Fact]
    public void OtherTargetsAndOrdinaryApps_ArentChanged()
    {
        Load(Job(Schedule), Config(containerApps: false)).Manifest.Resources["nightly"].IsDeployable.ShouldBeTrue();

        var (app, plan) = Load("resource nightly 'Microsoft.App/containerApps@2025-07-01' = {\n}");
        app.Resources["nightly"].IsDeployable.ShouldBeTrue();
        app.Resources["nightly"].Annotations.ShouldBeNull();
        plan.Problems.ShouldBeEmpty();
    }
}
