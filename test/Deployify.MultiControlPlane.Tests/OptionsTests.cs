using System.Linq;
using Deployify.ControlPlane.Options;
using Deployify.MultiControlPlane.Options;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

public sealed class OptionsTests
{
    private static MultiControlPlaneOptions With(ApplicationOptions app, string id = "shop") => new() { Applications = { [id] = app } };

    private static ApplicationOptions App() => new() { WorkingDirectory = "/srv/shop" };

    [Fact]
    public void Good_settings_have_no_problems()
    {
        var app = App();
        app.Columns["production"] = "PROD";
        app.Environments["production"] = new EnvironmentPolicy { Approvers = ["role:managers"] };

        With(app).Validate().ShouldBeEmpty();
    }

    [Fact]
    public void Problems_name_the_application_and_the_setting()
    {
        new MultiControlPlaneOptions { Administrators = ["*"] }.Validate().ShouldHaveSingleItem().ShouldContain("administrators must be named users or roles");
        With(App(), "my shop").Validate().ShouldHaveSingleItem().ShouldContain("part of its address");
        With(new ApplicationOptions()).Validate().ShouldHaveSingleItem().ShouldStartWith("MultiControlPlane:Applications:shop:WorkingDirectory");

        var unknown = App();
        unknown.Columns["production"] = "live";
        With(unknown).Validate().ShouldHaveSingleItem().ShouldContain("isn't one of the columns (dev, staging, prod)");

        var twice = App();
        twice.Columns["eu"] = "prod";
        twice.Columns["us"] = "prod";
        With(twice).Validate().ShouldHaveSingleItem().ShouldContain("eu and us in the same column");

        var nobody = App();
        nobody.Environments["prod"] = new EnvironmentPolicy();
        With(nobody).Validate().ShouldHaveSingleItem().ShouldStartWith("MultiControlPlane:Applications:shop:Environments:prod needs 1 approval(s)");
    }

    [Fact]
    public void A_bad_shared_viewer_is_reported_once()
    {
        var options = With(App());
        options.Applications["billing"] = new ApplicationOptions { WorkingDirectory = "/srv/billing" };
        options.Viewers = ["jan"];

        options.Validate().ShouldHaveSingleItem().ShouldStartWith("MultiControlPlane:Viewers: 'jan'");
    }

    [Fact]
    public void An_application_uses_the_shared_settings_it_does_not_set()
    {
        var options = With(App());
        options.PublicUrl = "https://deploy.acme.test/";
        options.Viewers = ["role:everyone"];
        options.Applications["old"] = new ApplicationOptions { WorkingDirectory = "/srv/old", Viewers = ["role:old"], Cli = "dotnet", CliArgs = ["deployify"] };

        var shop = options.For("shop", options.Applications["shop"]);
        shop.PublicUrl.ShouldBe("https://deploy.acme.test/apps/shop");
        shop.Viewers.ShouldBe(["role:everyone"]);
        shop.Cli.ShouldBe("deployify");

        var old = options.For("old", options.Applications["old"]);
        old.Viewers.ShouldBe(["role:old"]);
        (old.Cli, old.CliArgs.Single()).ShouldBe(("dotnet", "deployify"));
    }
}
