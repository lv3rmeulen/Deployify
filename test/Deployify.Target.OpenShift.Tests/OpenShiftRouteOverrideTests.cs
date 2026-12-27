using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>routes.services: one service's Route settings, over the environment's routes settings.</summary>
public sealed class OpenShiftRouteOverrideTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary><see cref="Fixtures.WithHttps"/> and a frontend container with only an external http endpoint.</summary>
    private static AspireManifest Manifest()
    {
        var manifest = Fixtures.WithHttps();
        manifest.Resources["frontend"] = new AspireResource
        {
            Type = "container.v0",
            Image = "quay.io/shop/frontend:1",
            Bindings = new Dictionary<string, AspireBinding>
            {
                ["http"] = new() { Scheme = "http", Protocol = "tcp", Transport = "http", ContainerPort = 3000, IsExternal = true }
            }
        };
        return manifest;
    }

    private static async Task<TempDir> GenerateAsync(object routes, AspireManifest? manifest = null, CapturingLoggers? loggers = null)
    {
        var dir = new TempDir();
        var target = new OpenShiftDeploymentTarget(
            Substitute.For<IPublisher>(), loggers ?? new CapturingLoggers(), new FakeProcessRunner());
        await target.GenerateAsync(manifest ?? Manifest(), Fixtures.Config(new { routes }), dir.Path, Ct);
        return dir;
    }

    private static string Route(TempDir dir, string service) => File.ReadAllText(dir.File(service, "route.yaml"));

    [Fact]
    public async Task EachServiceCanEndTlsWhereItNeeds()
    {
        using var dir = await GenerateAsync(new
        {
            termination = "reencrypt",
            services = new
            {
                web = new { termination = "passthrough", insecureEdgeTerminationPolicy = "None" },
                frontend = new { termination = "edge" }
            }
        });

        Route(dir, "api").ShouldContain("termination: reencrypt");
        File.ReadAllText(dir.File("api", "service.yaml")).ShouldContain("serving-cert-secret-name");

        var web = Route(dir, "web");
        web.ShouldContain("termination: passthrough");
        web.ShouldContain("insecureEdgeTerminationPolicy: None");
        web.ShouldContain("targetPort: https\n");
        File.ReadAllText(dir.File("web", "service.yaml")).ShouldNotContain("serving-cert-secret-name");

        var frontend = Route(dir, "frontend");
        frontend.ShouldContain("termination: edge");
        frontend.ShouldContain("insecureEdgeTerminationPolicy: Redirect");
        frontend.ShouldContain("targetPort: http\n");
    }

    [Fact]
    public async Task WithoutAnOverride_TheServiceWithNoHttpsEndpoint_StillStopsTheEnvironment()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => GenerateAsync(new { termination = "reencrypt" }));

        ex.Message.ShouldContain("routes.termination is 'reencrypt'");
        ex.Message.ShouldContain("'frontend' has no https endpoint");
        ex.Message.ShouldContain("routes.services.frontend.termination to 'edge'");
    }

    [Fact]
    public async Task AnOverridesOwnSettingsAreWhatErrorsName()
    {
        var invalid = await Should.ThrowAsync<InvalidOperationException>(() =>
            GenerateAsync(new { services = new { api = new { termination = "tls" } } }));
        var project = await Should.ThrowAsync<InvalidOperationException>(() =>
            GenerateAsync(new { services = new { api = new { termination = "passthrough" } } }));

        invalid.Message.ShouldContain("routes.services.api.termination 'tls' is not valid");
        project.Message.ShouldContain("routes.services.api.termination is 'passthrough'");
        project.Message.ShouldContain("'api' is a project");
    }

    [Fact]
    public async Task AnOverride_TakesOnlyWhatItSets_AndItsNameInAnyCase()
    {
        using var dir = await GenerateAsync(new
        {
            insecureEdgeTerminationPolicy = "None",
            services = new Dictionary<string, object> { ["FRONTEND"] = new { insecureEdgeTerminationPolicy = "Allow" } }
        });

        var frontend = Route(dir, "frontend");
        frontend.ShouldContain("termination: edge");
        frontend.ShouldContain("insecureEdgeTerminationPolicy: Allow");
        Route(dir, "api").ShouldContain("insecureEdgeTerminationPolicy: None");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("web")]
    public async Task Passthrough_CantAllowPlainHttp(string? service)
    {
        object routes = service is null
            ? new { termination = "passthrough", insecureEdgeTerminationPolicy = "Allow", services = new { api = new { termination = "edge" } } }
            : new { services = new Dictionary<string, object> { [service] = new { termination = "passthrough", insecureEdgeTerminationPolicy = "Allow" } } };

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => GenerateAsync(routes, Fixtures.WithHttps()));

        ex.Message.ShouldContain("'web' has a passthrough Route, which can't allow plain HTTP");
        ex.Message.ShouldContain(service is null ? "set routes.insecureEdgeTerminationPolicy" : "set routes.services.web.insecureEdgeTerminationPolicy");
    }

    [Fact]
    public async Task AServiceListedThatGetsNoRoute_IsWarnedAbout()
    {
        var loggers = new CapturingLoggers();

        using var dir = await GenerateAsync(new { services = new { redis = new { termination = "edge" }, wbe = new { termination = "edge" } } },
            Fixtures.Manifest(), loggers);

        loggers.Warnings.Count(w => w.Contains("routes.services lists")).ShouldBe(2);
        loggers.Warnings.ShouldContain(w => w.Contains("'wbe'"));
        loggers.Warnings.ShouldContain(w => w.Contains("'redis'"));
    }

    [Fact]
    public async Task Explain_ShowsEachServicesTermination()
    {
        var target = new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), new CapturingLoggers(), new FakeProcessRunner());
        var config = Fixtures.Config(new { routes = new { termination = "reencrypt", services = new { frontend = new { termination = "edge" } } } });

        var services = await target.ExplainAsync(Manifest(), config, Ct);

        services.Single(s => s.Name == "api").AdditionalInfo["route tls"].ShouldBe("reencrypt");
        services.Single(s => s.Name == "frontend").AdditionalInfo["route tls"].ShouldBe("edge");
    }
}
