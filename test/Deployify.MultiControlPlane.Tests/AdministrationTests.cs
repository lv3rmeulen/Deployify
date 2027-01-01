using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Requests;
using Deployify.ControlPlane.Security;
using Deployify.ControlPlane.Tests;
using Deployify.MultiControlPlane.Applications;
using Deployify.MultiControlPlane.Options;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

/// <summary>Adding, changing and removing applications while the app runs.</summary>
public sealed class AdministrationTests : IAsyncLifetime
{
    private static readonly Actor s_root = new("root", ["admins"]);
    private static readonly Actor s_jan = new("jan", ["developers"]);

    private readonly ApplicationsFixture _f = new();
    private readonly string _directory = ApplicationsFixture.NewDirectory(ControlPlaneFixture.StateFile);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _f.Registry.StartAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        await _f.Registry.StopAsync(CancellationToken.None);
        _f.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private ApplicationOptions Warehouse() => new()
    {
        Name = "Warehouse",
        WorkingDirectory = _directory,
        Viewers = ["user:bob"],
        Environments = { ["prod"] = new EnvironmentPolicy { PromoteFrom = "staging", Deployers = ["role:developers"], Approvers = ["user:ann"], RequireSignature = true } }
    };

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(25, Ct);
        }

        condition().ShouldBeTrue();
    }

    [Fact]
    public async Task Only_administrators_may()
    {
        const string no = "Only administrators can add, change and remove applications.";

        (await _f.Registry.AddAsync(s_jan, "warehouse", Warehouse(), Ct)).ShouldBe(no);
        (await _f.Registry.UpdateAsync(s_jan, "shop", Warehouse(), Ct)).ShouldBe(no);
        (await _f.Registry.RemoveAsync(s_jan, "shop", Ct)).ShouldBe(no);
        (await _f.Registry.InspectAsync(s_jan, _directory, Ct)).Error.ShouldBe(no);
        _f.Registry.All.Count.ShouldBe(2);
        File.Exists(_f.Options.ApplicationsFile).ShouldBeFalse();
    }

    [Fact]
    public async Task An_added_application_works_at_once_and_is_back_after_a_restart()
    {
        (await _f.Registry.AddAsync(s_root, "warehouse", Warehouse(), Ct)).ShouldBeNull();

        _f.Registry.All.Select(a => a.Name).ShouldBe(["billing", "Shop", "Warehouse"]);
        _f.Registry.Find(s_jan, "warehouse").ShouldNotBeNull();
        _f.Registry.Find(new Actor("eve", []), "warehouse").ShouldBeNull();
        await Until(() => _f.App("warehouse").IsReady);
        (await _f.Registry.CreateAsync(s_jan, "warehouse", new RequestInput(RequestKind.Promote, "prod", null, null, null, null), "https://x.test", Ct)).Error.ShouldBeNull();

        var restarted = _f.Create();
        await restarted.StartAsync(Ct);
        var app = restarted.All.Single(a => a.Id == "warehouse");
        app.IsManaged.ShouldBeTrue();
        app.Options.Viewers.ShouldBe(["user:bob"]);
        var prod = app.Settings.Policy("PROD"); // names still ignore case
        (prod.PromoteFrom, prod.RequireSignature, prod.Approvers.Single(), prod.RequiredApprovals).ShouldBe(("staging", true, "user:ann", 1));
        await restarted.StopAsync(Ct);
    }

    [Fact]
    public async Task What_is_not_right_is_not_added()
    {
        async Task<string> Why(string id, Action<ApplicationOptions> change)
        {
            var app = Warehouse();
            change(app);
            return (await _f.Registry.AddAsync(s_root, id, app, Ct)).ShouldNotBeNull();
        }

        (await Why("SHOP", _ => { })).ShouldContain("already is an application with the ID 'shop'");
        (await Why("my app", _ => { })).ShouldContain("part of its address");
        (await Why("w", a => a.WorkingDirectory = Path.Combine(_directory, "nothing"))).ShouldContain("doesn't exist");
        (await Why("w", a => a.WorkingDirectory = "src/AppHost")).ShouldBe("Give the folder's full path.");
        (await Why("w", a => a.Environments["prod"].Approvers = ["ann"])).ShouldStartWith("Environments:prod:Approvers: 'ann' must be");
        // The folder is shop's already, so its state is too.
        (await Why("w", a => a.WorkingDirectory = _f.Options.Applications["shop"].WorkingDirectory)).ShouldContain("keep their state in the same place");

        _f.Registry.All.Count.ShouldBe(2);
        File.Exists(_f.Options.ApplicationsFile).ShouldBeFalse();
    }

    [Fact]
    public async Task A_changed_application_follows_its_new_rules()
    {
        (await _f.Registry.AddAsync(s_root, "warehouse", Warehouse(), Ct)).ShouldBeNull();
        var before = _f.App("warehouse");
        var changed = Warehouse();
        changed.Environments["prod"].Deployers = ["role:operations"];

        (await _f.Registry.UpdateAsync(s_root, "warehouse", changed, Ct)).ShouldBeNull();

        _f.App("warehouse").ShouldNotBe(before);
        _f.Registry.Find(s_jan, "warehouse").ShouldBeNull();
        _f.Registry.Find(new Actor("piet", ["operations"]), "warehouse").ShouldNotBeNull();
    }

    [Fact]
    public async Task A_removed_application_leaves_its_state_alone()
    {
        (await _f.Registry.AddAsync(s_root, "warehouse", Warehouse(), Ct)).ShouldBeNull();
        await Until(() => _f.App("warehouse").IsReady);
        var request = (await _f.Registry.CreateAsync(s_jan, "warehouse", new RequestInput(RequestKind.Promote, "prod", null, null, null, null), "https://x.test", Ct)).Request!;

        (await _f.Registry.RemoveAsync(s_root, "warehouse", Ct)).ShouldBeNull();
        _f.Registry.Find(s_root, "warehouse").ShouldBeNull();

        // Added again, it has the request that was waiting.
        (await _f.Registry.AddAsync(s_root, "warehouse", Warehouse(), Ct)).ShouldBeNull();
        await Until(() => _f.App("warehouse").IsReady);
        _f.App("warehouse").Requests.Get("prod", request.Id)!.Status.ShouldBe(RequestStatus.Pending);
    }

    [Fact]
    public async Task One_that_is_busy_is_not_removed()
    {
        (await _f.Registry.AddAsync(s_root, "warehouse", Warehouse(), Ct)).ShouldBeNull();
        _f.App("warehouse").TryBeginChange().ShouldBeTrue();

        (await _f.Registry.RemoveAsync(s_root, "warehouse", Ct)).ShouldNotBeNull().ShouldContain("Try again when it's done");

        _f.App("warehouse").EndChange();
        (await _f.Registry.RemoveAsync(s_root, "warehouse", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Applications_in_the_settings_are_changed_there()
    {
        (await _f.Registry.RemoveAsync(s_root, "shop", Ct)).ShouldNotBeNull().ShouldContain("MultiControlPlane:Applications:shop");
        (await _f.Registry.UpdateAsync(s_root, "shop", Warehouse(), Ct)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("{ not json", "can't be read")]
    [InlineData("""{ "applications": { "w": { "workingDirectory": "/srv/w", "viewer": ["user:bob"] } } }""", "viewer")]
    [InlineData("""{ "applications": { "w": { "workingDirectory": "/srv/w", "viewers": ["bob"] } } }""", "'bob' must be")]
    [InlineData("""{ "applications": { "Shop": { "workingDirectory": "/srv/w" } } }""", "Take it out of one of them")]
    [InlineData("""{ "formatVersion": 2 }""", "newer control plane")]
    public async Task It_does_not_start_with_a_file_that_is_not_right(string content, string why)
    {
        await File.WriteAllTextAsync(_f.Options.ApplicationsFile, content, Ct);

        (await Should.ThrowAsync<InvalidOperationException>(() => _f.Create().StartAsync(Ct))).Message.ShouldContain(why);
    }

    [Fact]
    public async Task It_does_not_start_without_applications_when_nobody_can_add_one()
    {
        _f.Options.Applications.Clear();
        await _f.Create().StartAsync(Ct);

        _f.Options.Administrators.Clear();
        (await Should.ThrowAsync<InvalidOperationException>(() => _f.Create().StartAsync(Ct))).Message.ShouldContain("nobody can add one");
    }

    [Fact]
    public void The_form_fills_in_what_the_folder_tells()
    {
        var form = new ApplicationForm(["dev", "staging", "prod"]) { Directory = @"C:\repos\Shop\src\Acme.Shop.AppHost\" };
        form.Found([new("dev", "Compose"), new("production", "Kubernetes"), new("staging", "Kubernetes")]);

        (form.Name, form.Id).ShouldBe(("Acme.Shop", "acme-shop"));
        form.Environments.Select(e => (e.Name, e.Column, e.PromoteFrom)).ShouldBe([("dev", "dev", ""), ("production", "", ""), ("staging", "staging", "dev")]);

        var production = form.Environments[1];
        (production.Column, production.PromoteFrom, production.Approvers) = ("prod", "staging", "role:managers, user:ann,");
        var app = form.Build();
        app.Columns.ShouldBe(new() { ["production"] = "prod" });
        app.Environments["production"].Approvers.ShouldBe(["role:managers", "user:ann"]);
        app.Environments.ShouldNotContainKey("dev");
        // Only there for the order: nobody can request anything in it.
        AccessPolicy.CanRequest(s_jan, app.Environments["staging"]).ShouldBeFalse();
        new MultiControlPlaneOptions().Validate("acme-shop", app).ShouldBeEmpty();
    }

    [Fact]
    public void Editing_keeps_what_the_form_does_not_show()
    {
        var original = Warehouse();
        original.EnvironmentVariables["KUBECONFIG"] = "/run/secrets/w";
        original.Environments["pr-1"] = new EnvironmentPolicy { Approvers = ["user:ann"] };
        var form = new ApplicationForm(["dev", "staging", "prod"], "warehouse", original);
        form.Found([new("staging", "Compose"), new("prod", "Compose")]);
        form.Environments[1].Deployers = "";

        var app = form.Build();

        app.EnvironmentVariables["KUBECONFIG"].ShouldBe("/run/secrets/w");
        app.Environments["pr-1"].Approvers.ShouldBe(["user:ann"]);
        app.Environments["prod"].Deployers.ShouldBeEmpty();
        app.Environments["prod"].PromoteFrom.ShouldBe("staging");
        original.Environments["prod"].Deployers.ShouldBe(["role:developers"]); // untouched
    }
}
