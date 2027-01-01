using System;
using System.Collections.Generic;
using Deployify.ControlPlane.Options;
using Deployify.MultiControlPlane.Applications;
using Shouldly;
using Xunit;

namespace Deployify.MultiControlPlane.Tests;

public sealed class ApplicationCliTests
{
    private static readonly ControlPlaneOptions s_settings = new() { WorkingDirectory = "/srv/shop", Cli = "dotnet", CliArgs = ["deployify"] };

    [Fact]
    public void A_run_gets_its_own_applications_variables_and_none_of_this_apps_settings()
    {
        const string secret = "MultiControlPlane__Applications__billing__EnvironmentVariables__REGISTRY_PASSWORD";
        Environment.SetEnvironmentVariable(secret, "billing's");
        try
        {
            var start = new ApplicationCli(s_settings, new Dictionary<string, string> { ["REGISTRY_PASSWORD"] = "shop's" })
                .StartInfo(["plan", "--env", "prod"], null);

            start.Environment["REGISTRY_PASSWORD"].ShouldBe("shop's");
            start.Environment.ContainsKey(secret).ShouldBeFalse();
            start.Environment.ContainsKey("PATH").ShouldBeTrue();
            start.ArgumentList.ShouldBe(["deployify", "plan", "--env", "prod"]);
            start.WorkingDirectory.ShouldBe("/srv/shop");
        }
        finally
        {
            Environment.SetEnvironmentVariable(secret, null);
        }
    }

    [Fact]
    public void An_application_cannot_change_who_a_release_says_asked_for_it()
        => new ApplicationCli(s_settings, new Dictionary<string, string> { ["DEPLOYIFY_ACTOR"] = "someone else" })
            .StartInfo(["apply"], new Dictionary<string, string> { ["DEPLOYIFY_ACTOR"] = "jan" })
            .Environment["DEPLOYIFY_ACTOR"].ShouldBe("jan");
}
