using System.Linq;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>Run-once jobs as Nomad batch jobs.</summary>
public sealed class NomadJobRunTests
{
    private static JsonObject ServiceJob() => JsonNode.Parse("""
        {
          "ID": "migrations", "Name": "migrations", "Type": "service",
          "Meta": { "deployify-managed": "true" },
          "Update": { "MaxParallel": 1 },
          "TaskGroups": [{
            "Name": "migrations", "Count": 3,
            "Update": { "AutoRevert": true },
            "Services": [{ "Name": "migrations", "Checks": [{ "Type": "http" }], "CanaryTags": ["canary"] }],
            "Tasks": [
              { "Name": "daprd", "Lifecycle": { "Hook": "prestart", "Sidecar": true } },
              { "Name": "migrations", "Driver": "docker" }
            ]
          }]
        }
        """)!.AsObject();

    [Fact]
    public void AServiceJob_BecomesAOneShotBatchJob_UnderTheSameId()
    {
        var job = NomadJobRuns.ToBatch(ServiceJob(), "migrations", "20261212-150405");

        job["ID"]!.GetValue<string>().ShouldBe("migrations");
        job["Type"]!.GetValue<string>().ShouldBe("batch");
        job["Update"].ShouldBeNull();
        job["Meta"]!.AsObject().ContainsKey(NomadClient.ManagedMetaKey).ShouldBeFalse();
        job["Meta"]![NomadJobRuns.JobMetaKey]!.GetValue<string>().ShouldBe("migrations");
        job["Meta"]![NomadJobRuns.RunMetaKey]!.GetValue<string>().ShouldBe("20261212-150405");

        var group = job["TaskGroups"]![0]!;
        group["Count"]!.GetValue<int>().ShouldBe(1);
        group["Update"].ShouldBeNull();
        group["RestartPolicy"]!["Attempts"]!.GetValue<int>().ShouldBe(0);
        group["RestartPolicy"]!["Mode"]!.GetValue<string>().ShouldBe("fail");
        group["ReschedulePolicy"]!["Attempts"]!.GetValue<int>().ShouldBe(0);
        var service = group["Services"]![0]!.AsObject();
        service.ContainsKey("Checks").ShouldBeFalse();
        service.ContainsKey("CanaryTags").ShouldBeFalse();
    }

    [Fact]
    public void TheRunsAllocation_IsTheNewestOfItsVersion()
    {
        const string allocations = """
            [
              { "ID": "old", "JobVersion": 3, "CreateIndex": 50, "ClientStatus": "complete" },
              { "ID": "a1", "JobVersion": 4, "CreateIndex": 60, "ClientStatus": "failed",
                "TaskStates": { "migrations": { "Failed": true, "Events": [
                  { "Type": "Started", "DisplayMessage": "Task started by client" },
                  { "Type": "Terminated", "DisplayMessage": "Exit Code: 1" } ] } } }
            ]
            """;

        NomadJobRuns.Latest(allocations, 5).ShouldBeNull();
        var latest = NomadJobRuns.Latest(allocations, 4)!.Value;
        latest.Id.ShouldBe("a1");
        latest.ClientStatus.ShouldBe("failed");
        latest.Reason.ShouldBe("migrations: Terminated: Exit Code: 1");
        NomadJobRuns.Latest(allocations, 3)!.Value.ClientStatus.ShouldBe("complete");
    }
}
