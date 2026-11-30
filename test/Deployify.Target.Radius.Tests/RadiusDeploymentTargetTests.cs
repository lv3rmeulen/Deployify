using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ServiceLogs;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.Radius.Tests;

public sealed class RadiusDeploymentTargetTests : IDisposable
{
    private readonly string _output = Path.Combine(Path.GetTempPath(), "deployify-radius-test-" + Path.GetRandomFileName());

    public void Dispose()
    {
        if (Directory.Exists(_output))
        {
            Directory.Delete(_output, recursive: true);
        }
    }

    private static RadiusDeploymentTarget Target(FakeRad rad)
        => new(Substitute.For<IPublisher>(), rad, NullLogger<RadiusDeploymentTarget>.Instance);

    private static bool Is(Deployify.Core.Processes.ProcessSpec spec, params string[] prefix)
        => spec.Args.Take(prefix.Length).SequenceEqual(prefix);

    [Fact]
    public async Task Ping_succeeds_when_rad_can_list_resources_in_the_scope()
    {
        var rad = new FakeRad(_ => FakeRad.Ok("[]"));

        var (ok, error) = await Target(rad).PingAsync(RadiusFixtures.Config(), TestContext.Current.CancellationToken);

        ok.ShouldBeTrue(error);
        rad.Calls.Single().FileName.ShouldBe("rad");
        rad.Calls.Single().Args.ShouldBe(
            ["resource", "list", "--output", "json", "--group", "shop-prod", "--environment", "prod"]);
    }

    [Fact]
    public async Task Ping_reports_rad_s_error()
    {
        var rad = new FakeRad(_ => FakeRad.Fail("no workspace"));

        var (ok, error) = await Target(rad).PingAsync(RadiusFixtures.Config(), TestContext.Current.CancellationToken);

        ok.ShouldBeFalse();
        error.ShouldNotBeNull().ShouldContain("no workspace");
    }

    [Fact]
    public async Task Apply_runs_rad_deploy_on_the_generated_bicep_in_the_configured_scope()
    {
        var rad = new FakeRad(_ => FakeRad.Ok());

        var results = await Target(rad).ApplyAsync(
            RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, TestContext.Current.CancellationToken);

        results.ShouldAllBe(r => r.Success);
        results.Select(r => r.ServiceName).ShouldBe(["api", "cache"], ignoreOrder: true);
        var deploy = rad.Calls.Single();
        deploy.Args.ShouldBe(["deploy", "deployify-prod.bicep", "--group", "shop-prod", "--environment", "prod"]);
        Path.GetFullPath(deploy.WorkingDirectory!).ShouldBe(Path.GetFullPath(_output));
        File.Exists(Path.Combine(_output, "deployify-prod.bicep")).ShouldBeTrue();
    }

    [Fact]
    public async Task Apply_reports_a_failed_rad_deploy_on_every_service()
    {
        var rad = new FakeRad(_ => FakeRad.Fail("provisioning failed", exitCode: 2));

        var results = await Target(rad).ApplyAsync(
            RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, TestContext.Current.CancellationToken);

        results.ShouldAllBe(r => !r.Success);
        results.ShouldAllBe(r => r.Error!.Contains("rad deploy exited with 2") && r.Error.Contains("provisioning failed"));
    }

    [Fact]
    public async Task Plan_creates_updates_and_deletes_by_comparing_with_the_live_containers()
    {
        var rad = new FakeRad(spec =>
        {
            if (Is(spec, "resource", "list"))
            {
                return FakeRad.Ok("""[ { "name": "api" }, { "name": "stale" } ]""");
            }

            if (Is(spec, "resource", "show"))
            {
                // Same everything except the image: a new tag is an update.
                return FakeRad.Ok("""
                    {
                      "name": "api",
                      "properties": {
                        "container": {
                          "image": "registry.example.com/shop/api:0.9",
                          "ports": { "http": { "containerPort": 8080 } },
                          "env": {
                            "ASPNETCORE_ENVIRONMENT": { "value": "Production" },
                            "ConnectionStrings__cache": { "value": "cache:6379" }
                          }
                        }
                      }
                    }
                    """);
            }

            return FakeRad.Fail("unexpected call");
        });

        var plan = await Target(rad).PlanAsync(
            RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, TestContext.Current.CancellationToken);

        plan.ToUpdate.ShouldBe(["api"]);
        plan.ToCreate.ShouldBe(["cache"]);
        plan.ToDelete.ShouldBe(["stale"]);
        plan.IsUpToDate.ShouldBeFalse();
    }

    [Fact]
    public async Task Diff_names_the_field_that_changed()
    {
        var rad = new FakeRad(spec => Is(spec, "resource", "list")
            ? FakeRad.Ok("""[ { "name": "api" }, { "name": "cache" } ]""")
            : FakeRad.Ok("""
                {
                  "properties": {
                    "container": {
                      "image": "registry.example.com/shop/api:1.0",
                      "ports": { "http": { "containerPort": 8080 } },
                      "env": {
                        "ASPNETCORE_ENVIRONMENT": { "value": "Staging" },
                        "ConnectionStrings__cache": { "value": "cache:6379" }
                      }
                    },
                    "extensions": [ { "kind": "manualScaling", "replicas": 1 } ]
                  }
                }
                """));

        var diff = await Target(rad).DiffAsync(
            RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, TestContext.Current.CancellationToken);

        var env = diff.Single(d => d.ServiceName == "api" && d.Kind == DiffKind.Changed);
        env.Field.ShouldBe("env.ASPNETCORE_ENVIRONMENT");
        env.OldValue.ShouldBe("Staging");
        env.NewValue.ShouldBe("Production");
    }

    [Fact]
    public async Task A_container_that_cannot_be_read_back_is_unknown_not_unchanged()
    {
        var rad = new FakeRad(spec => Is(spec, "resource", "list")
            ? FakeRad.Ok("""[ { "name": "api" }, { "name": "cache" } ]""")
            : FakeRad.Fail("control plane unavailable"));

        var plan = await Target(rad).PlanAsync(
            RadiusFixtures.Manifest(), RadiusFixtures.Config(), _output, TestContext.Current.CancellationToken);

        plan.Unknown.Select(u => u.ServiceName).ShouldBe(["api", "cache"], ignoreOrder: true);
        plan.IsUpToDate.ShouldBeFalse();
    }

    [Fact]
    public async Task An_application_that_was_never_deployed_has_nothing_managed()
    {
        var rad = new FakeRad(_ => FakeRad.Fail("application 'deployify-prod' was not found"));

        var managed = await Target(rad).ListManagedAsync(RadiusFixtures.Config(), TestContext.Current.CancellationToken);

        managed.ShouldBeEmpty();
    }

    [Fact]
    public async Task Listing_managed_services_fails_when_rad_cannot_be_asked()
    {
        var rad = new FakeRad(_ => FakeRad.Fail("connection refused"));

        await Should.ThrowAsync<InvalidOperationException>(
            () => Target(rad).ListManagedAsync(RadiusFixtures.Config(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Deleting_a_service_removes_the_container_and_its_secret_store()
    {
        var rad = new FakeRad(_ => FakeRad.Ok());

        await Target(rad).DeleteServiceAsync(
            RadiusFixtures.Config(), "api", new DeleteOptions(), TestContext.Current.CancellationToken);

        rad.Calls.Select(c => string.Join(' ', c.Args)).ShouldBe(
        [
            "resource delete Applications.Core/containers api --yes --group shop-prod",
            "resource delete Applications.Core/secretStores api-secrets --yes --group shop-prod"
        ]);
    }

    [Fact]
    public async Task Deleting_a_service_that_is_already_gone_is_not_an_error()
    {
        var rad = new FakeRad(_ => FakeRad.Fail("resource not found"));

        await Target(rad).DeleteServiceAsync(
            RadiusFixtures.Config(), "api", new DeleteOptions { KeepSecrets = true }, TestContext.Current.CancellationToken);

        rad.Calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task Destroy_deletes_the_application()
    {
        var rad = new FakeRad(_ => FakeRad.Ok());

        var lines = await Target(rad).DestroyEnvironmentAsync(
            RadiusFixtures.Config(), new DeleteOptions(), TestContext.Current.CancellationToken);

        rad.Calls.Single().Args.ShouldBe(["application", "delete", "deployify-prod", "--yes", "--group", "shop-prod"]);
        lines.Single().ShouldContain("deployify-prod");
    }

    [Fact]
    public async Task Logs_refuse_since_because_rad_cannot_filter_by_time()
    {
        var rad = new FakeRad(_ => FakeRad.Ok());
        var query = new ServiceLogQuery { Service = "api", Since = DateTimeOffset.UtcNow };

        await Should.ThrowAsync<ServiceLogsException>(async () =>
        {
            await foreach (var _ in Target(rad).ReadLogsAsync(RadiusFixtures.Config(), query, TestContext.Current.CancellationToken))
            {
            }
        });
    }

    [Fact]
    public async Task Logs_keep_the_last_lines_when_a_tail_is_asked_for()
    {
        var rad = new FakeRad(_ => FakeRad.Ok("one\ntwo\nthree\n"));
        var query = new ServiceLogQuery { Service = "api", Tail = 2 };

        var lines = new System.Collections.Generic.List<string>();
        await foreach (var line in Target(rad).ReadLogsAsync(RadiusFixtures.Config(), query, TestContext.Current.CancellationToken))
        {
            lines.Add(line.Text);
        }

        lines.ShouldBe(["two", "three"]);
        rad.Calls.Single().Args.Take(4).ShouldBe(["resource", "logs", "containers", "api"]);
    }

    [Theory]
    [InlineData("repo/api:1.0", "repo/api", "1.0")]
    [InlineData("localhost:5000/api", "localhost:5000/api", null)]
    [InlineData("repo/api@sha256:abc", "repo/api", "sha256:abc")]
    [InlineData(null, null, null)]
    public void Images_are_split_for_display(string? image, string? name, string? tag)
        => RadiusDeploymentTarget.SplitImage(image).ShouldBe((name, tag));
}
