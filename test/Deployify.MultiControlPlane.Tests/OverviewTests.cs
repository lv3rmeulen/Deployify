using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Applications;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

/// <summary>What the main screen says about the applications' state.</summary>
public sealed class OverviewTests
{
    private static readonly DateTimeOffset s_now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] s_columns = ["dev", "staging", "prod"];

    private static EnvironmentView Env(string name, string? version = "1.0.0", string? drift = "InSync") => new()
    {
        Name = name,
        Target = "Kubernetes",
        Deployed = version is null ? null : new DeployedView { At = s_now.AddDays(-1), Version = version },
        Drift = drift is null ? null : new DriftView { Status = drift, CheckedAt = s_now.AddHours(-1) }
    };

    private static ReleaseView Release(string outcome)
        => new("r1", "prod", "Deploy", s_now.AddHours(-2), outcome, "1.1.0", null, null, null, "ci", null, null, 1);

    private static RequestSummary Request(string status) => new("q1", "prod", "Promote", "Promote staging → prod", status, "jan", s_now.AddHours(-1), 0, 1);

    private static ControlPlaneSnapshot Snapshot(params EnvironmentView[] environments) => new() { At = s_now, Environments = environments };

    [Fact]
    public void Environments_go_in_the_column_they_are_named_like_or_mapped_to()
    {
        var row = EnvironmentCells.Row(Snapshot(Env("Dev"), Env("production"), Env("pr-42")), s_columns,
            new Dictionary<string, string> { ["production"] = "prod" });

        row.Columns.Select(c => c?.Environment).ShouldBe(["Dev", null, "production"]);
        row.Others.ShouldHaveSingleItem().Environment.ShouldBe("pr-42");
    }

    [Fact]
    public void A_mapped_environment_goes_before_one_that_only_has_the_columns_name()
    {
        var row = EnvironmentCells.Row(Snapshot(Env("prod"), Env("live")), s_columns, new Dictionary<string, string> { ["live"] = "prod" });

        row.Columns[2]!.Environment.ShouldBe("live");
        row.Others.ShouldHaveSingleItem().Environment.ShouldBe("prod");
    }

    [Fact]
    public void A_cell_shows_what_matters_most()
    {
        static string Status(EnvironmentView e, params RequestSummary[] requests) => EnvironmentCells.Cell(e, requests).Status;
        var prod = Env("prod");

        Status(prod).ShouldBe("In sync");
        Status(Env("prod", drift: null)).ShouldBe("Deployed"); // never checked: not claimed to be in sync
        Status(Env("prod", version: null, drift: null)).ShouldBe("Not deployed");
        Status(Env("prod", drift: "Drifted"), Request("Pending")).ShouldBe("Drift");
        Status(prod, Request("Pending")).ShouldBe("Needs approval");
        Status(prod, Request("Running")).ShouldBe("Deploying");
        Status(prod with { LastRelease = Release("Failed") }).ShouldBe("Deploy failed");
        Status(prod with { LastRelease = Release("RolledBack") }).ShouldBe("Deploy rolled back");
        Status(prod with { LastRelease = Release("Failed"), Lock = new LockView("l", "apply", "ci", null, s_now, s_now) }).ShouldBe("Locked: apply");
        Status(prod with { Error = "denied" }).ShouldBe("Can't read state");
    }

    [Fact]
    public void Attention_lists_approvals_failures_and_drift()
    {
        var drifted = Env("staging", drift: "Drifted") with
        {
            Drift = new DriftView
            {
                Status = "Drifted", Since = s_now.AddHours(-3),
                Entries = [new DriftEntryView("api", "Changed", "replicas", "5", "3"), new DriftEntryView("api", "Changed", "cpu", "2", "1")]
            }
        };
        var snapshot = Snapshot(drifted, Env("prod") with { LastRelease = Release("Failed") }) with { OpenRequests = [Request("Pending"), Request("Running")] };

        var items = Attention.For("shop", "Shop", snapshot, s_now).ToList();

        items.Select(i => (i.Kind, i.Text, i.Detail)).ShouldBe(
        [
            (AttentionKind.Approval, "Promote staging → prod", "Requested by jan 1 h ago, 0 of 1 approvals"),
            (AttentionKind.Drift, "api in staging: replicas: 3 deployed, 5 live (and 1 more)", "Since 3 h ago"),
            (AttentionKind.Failed, "Deploy of 1.1.0 to prod failed", "2 h ago by ci, prod runs 1.0.0")
        ]);
        items[0].Href.ShouldBe("apps/shop/requests/prod/q1");
        Attention.Summary(items).ShouldBe("1 approval, 1 failed release, 1 drift alert");
    }

    [Fact]
    public void State_that_cannot_be_read_needs_attention_too()
    {
        Attention.For("shop", "Shop", new ControlPlaneSnapshot { At = s_now, Error = "no file" }, s_now).ShouldHaveSingleItem().Kind.ShouldBe(AttentionKind.Problem);
        Attention.For("shop", "Shop", Snapshot(Env("prod") with { Error = "denied" }), s_now).ShouldHaveSingleItem().Detail.ShouldBe("denied");
        Attention.For("shop", "Shop", Snapshot(Env("prod")), s_now).ShouldBeEmpty();
    }

    [Fact]
    public void The_checkout_is_read_from_loose_and_packed_branches_and_a_detached_head()
    {
        var root = Directory.CreateTempSubdirectory("deployify-git-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root, "src", "AppHost")).FullName;
            var heads = Directory.CreateDirectory(Path.Combine(root, ".git", "refs", "heads")).FullName;
            File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/main\n");
            GitCheckout.Read(app).ShouldBeNull(); // no commit yet

            File.WriteAllText(Path.Combine(root, ".git", "packed-refs"), "# pack-refs\naaa refs/heads/main\n");
            GitCheckout.Read(app).ShouldBe(new GitCheckout("main", "aaa"));

            File.WriteAllText(Path.Combine(heads, "main"), "bbb\n");
            GitCheckout.Read(app).ShouldBe(new GitCheckout("main", "bbb"));

            File.WriteAllText(Path.Combine(root, ".git", "HEAD"), "ccc\n");
            GitCheckout.Read(app).ShouldBe(new GitCheckout(null, "ccc"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
