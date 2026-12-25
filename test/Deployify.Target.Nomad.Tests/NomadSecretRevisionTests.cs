using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// A job's secrets are kept as revisions in its Nomad Variable, so new secrets never reach the
/// allocations already running and a reverted job version still finds its own.
/// </summary>
public sealed class NomadSecretRevisionTests
{
    private static readonly HashSet<int> None = [];

    [Fact]
    public void FirstSecrets_BecomeRevisionOne()
    {
        var (revision, items) = NomadSecretRevisions.Stage(null, new Dictionary<string, string> { ["DB"] = "a" }, None);

        revision.ShouldBe("r1");
        items.ShouldBe(new Dictionary<string, string> { ["r1__DB"] = "a" }, ignoreOrder: true);
    }

    [Fact]
    public void NewSecrets_AreAddedNextToTheOldOnes_WhichKeepTheirValues()
    {
        var current = new Dictionary<string, string> { ["r1__DB"] = "old" };

        var (revision, items) = NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "new" }, None);

        revision.ShouldBe("r2");
        items!["r1__DB"].ShouldBe("old");   // what the running version reads is untouched
        items["r2__DB"].ShouldBe("new");
    }

    [Fact]
    public void UnchangedSecrets_ReuseTheirRevision_AndWriteNothing()
    {
        var current = new Dictionary<string, string> { ["r1__DB"] = "a", ["r2__DB"] = "b" };

        NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "b" }, None)
            .ShouldBe(("r2", (Dictionary<string, string>?)null));
        NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "a" }, None).Revision
            .ShouldBe("r1");
    }

    [Fact]
    public void ASetThatGainsOrLosesAKey_IsANewRevision()
    {
        var current = new Dictionary<string, string> { ["r1__DB"] = "a" };

        NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "a", ["KEY"] = "k" }, None).Revision
            .ShouldBe("r2");
    }

    [Fact]
    public void ItemsFromBeforeRevisions_AreKept_ForTheVersionThatStillReadsThem()
    {
        var current = new Dictionary<string, string> { ["DB"] = "a" };

        var (revision, items) = NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "a" }, None);

        revision.ShouldBe("r1");
        items.ShouldBe(new Dictionary<string, string> { ["DB"] = "a", ["r1__DB"] = "a" }, ignoreOrder: true);
    }

    [Fact]
    public void OnlyTheNewestRevisionsAreKept()
    {
        var current = Enumerable.Range(1, 6).ToDictionary(n => $"r{n}__DB", n => $"v{n}");

        var (revision, items) = NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "v7" }, None);

        revision.ShouldBe("r7");
        items!.Keys.Order().ShouldBe(["r3__DB", "r4__DB", "r5__DB", "r6__DB", "r7__DB"]);
    }

    [Fact]
    public void TheRevisionTheRunningVersionReads_IsNeverDropped()
    {
        // Version 1 runs; later rollouts with new secrets all failed and were reverted.
        var current = Enumerable.Range(1, 6).ToDictionary(n => $"r{n}__DB", n => $"v{n}");

        var (_, items) = NomadSecretRevisions.Stage(current, new Dictionary<string, string> { ["DB"] = "v7" }, new HashSet<int> { 1 });

        items!.ShouldContainKey("r1__DB");
        items!.Count.ShouldBe(6);
    }

    [Fact]
    public void ItemKeys_ThatContainDoubleUnderscores_KeepThem()
    {
        var revisions = NomadSecretRevisions.Parse(new Dictionary<string, string>
        {
            ["r12__ConnectionStrings__db"] = "x",
            ["ConnectionStrings__db"] = "legacy"
        });

        revisions[12]["ConnectionStrings__db"].ShouldBe("x");
        revisions[0]["ConnectionStrings__db"].ShouldBe("legacy");
    }

    [Fact]
    public void ReferencedBy_ReadsTheRevisionsOfTheJobsTemplates()
    {
        const string job = """
            {"ID":"api","TaskGroups":[{"Tasks":[{"Templates":[
              {"EmbeddedTmpl":"{{ with nomadVar \"nomad/jobs/api\" -}}\nDB={{ index . \"r4__DB\" }}\n{{- end }}\n"}]}]}]}
            """;

        NomadSecretRevisions.ReferencedBy(job).ShouldBe([4]);
    }

    [Fact]
    public void ReferencedBy_AJobThatOnlyLooksUpAnotherService_ReadsNone()
    {
        var data = ServiceDiscovery.TemplateData("web", "web",
            new Dictionary<string, string> { ["API"] = ServiceDiscovery.Token("api") }, new Dictionary<string, string>(), "nomad");
        var job = JsonSerializer.Serialize(new { TaskGroups = new[] { new { Tasks = new[] { new { Templates = new[] { new { EmbeddedTmpl = data } } } } } } });

        data.ShouldContain("nomadVar");
        NomadSecretRevisions.ReferencedBy(job).ShouldBeEmpty();
    }

    [Fact]
    public void ReferencedBy_AJobFromBeforeRevisions_ReadsRevisionZero()
    {
        const string job = """
            {"ID":"api","TaskGroups":[{"Tasks":[{"Templates":[
              {"EmbeddedTmpl":"{{ with nomadVar \"nomad/jobs/api\" -}}\nDB={{ index . \"DB\" }}\n{{- end }}\n"}]}]}]}
            """;

        NomadSecretRevisions.ReferencedBy(job).ShouldBe([0]);
        NomadSecretRevisions.ReferencedBy(null).ShouldBeEmpty();
    }
}
