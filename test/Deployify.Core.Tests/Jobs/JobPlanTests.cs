using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Deployments;
using Deployify.Core.Interfaces;
using Deployify.Core.Jobs;
using Deployify.Core.Models;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests.Jobs;

public sealed class JobPlanTests
{
    /// <summary>
    /// postgres runs db; migrations and api use db; api waits for migrations to complete
    /// (the AppHost's WaitForCompletion, written by AddDeployify as a deployify.v0 entry).
    /// </summary>
    internal static AspireManifest Manifest(string waits = """
        [
          { "resource": "api", "waitsFor": "migrations", "type": "completion", "exitCode": 0 },
          { "resource": "migrations", "waitsFor": "db", "type": "healthy" }
        ]
        """, bool withWaits = true)
    {
        var json = $$"""
            {
              "resources": {
                "postgres": { "type": "container.v0", "image": "docker.io/library/postgres:17", "env": { "POSTGRES_PASSWORD": "x" } },
                "db": { "type": "value.v0", "parent": "postgres", "connectionString": "Host={postgres.bindings.tcp.host};Database=db" },
                "migrations": { "type": "project.v1", "path": "../Migrations/Migrations.csproj", "env": { "ConnectionStrings__db": "{db.connectionString}" } },
                "api": { "type": "project.v1", "path": "../Api/Api.csproj", "env": { "ConnectionStrings__db": "{db.connectionString}" } },
                "worker": { "type": "project.v1", "path": "../Worker/Worker.csproj" }
                {{(withWaits ? $$""", "deployify": { "type": "deployify.v0", "waits": {{waits}} }""" : "")}}
              }
            }
            """;
        return JsonSerializer.Deserialize<AspireManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }

    private static (AspireManifest Manifest, JobPlan Plan) Load(AspireManifest manifest, EnvironmentConfig? config = null)
    {
        config ??= new EnvironmentConfig();
        var loaded = manifest.WithInferredReferences().WithJobs(config);
        return (loaded, JobPlan.Build(loaded, config));
    }

    [Fact]
    public void WaitForCompletion_MakesARunOnceJob_AndTheWaitsEntryGoes()
    {
        var (manifest, _) = Load(Manifest());

        manifest.Resources.ShouldNotContainKey("deployify");
        manifest.Resources["migrations"].IsJob.ShouldBeTrue();
        manifest.Resources["migrations"].IsDeployable.ShouldBeFalse();
        manifest.Resources["migrations"].IsBuiltImage.ShouldBeTrue("its image is still built and published");
        ResourceTypes.Classify(manifest.Resources["migrations"]).Kind.ShouldBe(ResourceKind.Job);
        manifest.Resources["api"].IsDeployable.ShouldBeTrue();
        JobAnnotations.Names(manifest.Resources["api"], JobAnnotations.WaitsForCompletion).ShouldBe(["migrations"]);
        manifest.JobNames().ShouldBe(["migrations"]);
    }

    [Fact]
    public void TheJob_RunsAfterWhatItUses_AndBeforeWhatWaitsForIt()
    {
        var (_, plan) = Load(Manifest());

        plan.Problems.ShouldBeEmpty();
        var job = plan.Jobs.ShouldHaveSingleItem();
        job.Name.ShouldBe("migrations");
        job.Needs.ShouldBe(["postgres"]);
        job.WaitedOnBy.ShouldBe(["api"]);
        job.Timeout.ShouldBe(JobPlan.DefaultTimeout);
        plan.Prerequisites.ShouldBe(["postgres"]);
        plan.Describe().ShouldBe(["migrations (after postgres; before api)"]);
    }

    [Fact]
    public void RunOnce_InTheServiceOverrides_MakesAJob_WithoutDeployifyHosting()
    {
        var config = new EnvironmentConfig
        {
            ServiceOverrides = { ["migrations"] = new ServiceOverride { RunOnce = true, JobTimeoutSeconds = 90 } }
        };

        var (manifest, plan) = Load(Manifest(withWaits: false), config);

        manifest.Resources["migrations"].IsJob.ShouldBeTrue();
        var job = plan.Jobs.ShouldHaveSingleItem();
        job.Needs.ShouldBe(["postgres"]);
        job.WaitedOnBy.ShouldBeEmpty();
        job.Timeout.ShouldBe(TimeSpan.FromSeconds(90));
        plan.Describe().ShouldBe(["migrations (after postgres; before the other services)"]);
    }

    [Fact]
    public void RunOnceFalse_DeploysAWaitedForResourceAsAService()
    {
        var config = new EnvironmentConfig { ServiceOverrides = { ["migrations"] = new ServiceOverride { RunOnce = false } } };

        var (manifest, plan) = Load(Manifest(), config);

        manifest.Resources["migrations"].IsDeployable.ShouldBeTrue();
        plan.HasJobs.ShouldBeFalse();
    }

    [Fact]
    public void AJobWaitingForAnother_RunsAfterIt()
    {
        var (_, plan) = Load(Manifest("""
            [
              { "resource": "api", "waitsFor": "worker", "type": "completion" },
              { "resource": "worker", "waitsFor": "migrations", "type": "completion" }
            ]
            """));

        plan.Problems.ShouldBeEmpty();
        plan.Jobs.Select(j => j.Name).ShouldBe(["migrations", "worker"]);
        plan.Jobs[1].After.ShouldBe(["migrations"]);
    }

    [Fact]
    public void JobsWaitingForEachOther_AreAProblem()
    {
        var (_, plan) = Load(Manifest("""
            [
              { "resource": "worker", "waitsFor": "migrations", "type": "completion" },
              { "resource": "migrations", "waitsFor": "worker", "type": "completion" }
            ]
            """));

        plan.Problems.ShouldContain(p => p.Severity == ManifestDiagnosticSeverity.Error && p.Message.Contains("wait for each other"));
    }

    [Fact]
    public void AServiceAJobNeeds_CantWaitForAJob()
    {
        // migrations needs worker running first, but worker waits for migrations to complete.
        var (_, plan) = Load(Manifest("""
            [
              { "resource": "migrations", "waitsFor": "worker", "type": "healthy" },
              { "resource": "worker", "waitsFor": "migrations", "type": "completion" }
            ]
            """));

        plan.Problems.ShouldContain(p => p.Resource == "worker" && p.Message.Contains("waits for job 'migrations' to complete"));
    }

    [Fact]
    public void AServiceThatUsesAJob_IsAProblem()
    {
        var manifest = Manifest();
        manifest.Resources["api"].Env!["MIGRATIONS_URL"] = "{migrations.bindings.http.url}";

        var (_, plan) = Load(manifest);

        plan.Problems.ShouldContain(p => p.Resource == "api" && p.Message.Contains("uses 'migrations', which is a run-once job"));
    }

    [Fact]
    public void RunOnce_ForAResourceThatIsntThere_IsAWarning()
    {
        var (_, plan) = Load(Manifest(withWaits: false),
            new EnvironmentConfig { ServiceOverrides = { ["migrate"] = new ServiceOverride { RunOnce = true } } });

        plan.HasJobs.ShouldBeFalse();
        plan.Problems.ShouldHaveSingleItem().Severity.ShouldBe(ManifestDiagnosticSeverity.Warning);
    }

    [Fact]
    public void ForJob_TurnsOneJobBackIntoAWorkload_AndWithJobsAsWorkloads_AllOfThem()
    {
        var config = new EnvironmentConfig { ServiceOverrides = { ["worker"] = new ServiceOverride { RunOnce = true } } };
        var (manifest, _) = Load(Manifest(), config);

        var one = manifest.ForJob("migrations");
        one.Resources["migrations"].IsDeployable.ShouldBeTrue();
        one.Resources["worker"].IsJob.ShouldBeTrue();
        manifest.Resources["migrations"].IsJob.ShouldBeTrue("the original is left alone");

        var all = manifest.WithJobsAsWorkloads();
        all.Resources.Values.ShouldAllBe(r => !r.IsJob);
    }

    [Fact]
    public void AManifestReadBackFromState_KeepsItsJobs()
    {
        var (loaded, _) = Load(Manifest());
        var json = JsonSerializer.Serialize(loaded);
        var readBack = JsonSerializer.Deserialize<AspireManifest>(json)!;

        var (again, plan) = Load(readBack);

        again.Resources["migrations"].IsJob.ShouldBeTrue();
        plan.Jobs.ShouldHaveSingleItem().WaitedOnBy.ShouldBe(["api"]);
    }

    [Fact]
    public void TheAudit_StopsADeploy_WhenTheTargetCantRunJobs()
    {
        var (manifest, plan) = Load(Manifest());
        var target = Substitute.For<IDeploymentTarget>();
        target.DisplayName.Returns("Plugin X");

        var audit = ManifestAudit.CheckJobs(ManifestAudit.Run(manifest), plan, target);

        audit.Blocks(strict: false).ShouldBeTrue();
        audit.Diagnostics.ShouldContain(d => d.Message.Contains("Plugin X can't run run-once jobs") &&
                                             d.Message.Contains("serviceOverrides.migrations.runOnce"));

        var able = Substitute.For<IDeploymentTarget, IJobTarget>();
        ManifestAudit.CheckJobs(ManifestAudit.Run(manifest), plan, able).Blocks(strict: false).ShouldBeFalse();
    }

    [Fact]
    public async Task TheAudit_ChecksTheParametersAJobUses()
    {
        var manifest = Manifest();
        manifest.Resources["migrations"].Env!["ADMIN_PASSWORD"] = "{admin-password.value}";
        manifest.Resources["admin-password"] = new AspireResource
        {
            Type = "parameter.v0",
            ExtensionData = new Dictionary<string, JsonElement>
            {
                ["value"] = JsonSerializer.SerializeToElement("{admin-password.inputs.value}"),
                ["inputs"] = JsonSerializer.SerializeToElement(new { value = new { type = "string", secret = true } })
            }
        };
        var (loaded, _) = Load(manifest);

        var audit = await ManifestAudit.CheckParametersAsync(ManifestAudit.Run(loaded), loaded,
            Substitute.For<Deployify.Core.Expressions.IParameterSource>(), TestContext.Current.CancellationToken);

        audit.MissingValues.ShouldContain(d => d.Resource == "admin-password" && d.Message.Contains("'migrations'"));
    }
}
