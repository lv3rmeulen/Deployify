using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.CloudRun.Tests;

/// <summary>
/// A service that calls one with internal ingress needs VPC egress with all-traffic: without it, its calls to the
/// <c>*.run.app</c> address leave over the internet, and Cloud Run turns them away.
/// </summary>
public sealed class CloudRunReachabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnvironmentConfig Config(object cloudrun)
    {
        var config = Fixtures.Config();
        config.TargetConfig["cloudrun"] = JsonSerializer.SerializeToElement(cloudrun);
        return config;
    }

    private static async Task<IReadOnlyList<Core.Interfaces.ValidationResult>> ValidateAsync(EnvironmentConfig config)
    {
        var target = Fixtures.Target(new FakeProcessRunner());
        return await target.ValidateAsync(Fixtures.Manifest(), config, Directory.CreateTempSubdirectory("deployify-cloudrun-").FullName, Ct);
    }

    [Fact]
    public async Task TheDefaults_StopValidate_OnTheServiceThatCalls()
    {
        // web calls api; api has internal ingress; nothing sends web's calls through a VPC.
        var results = await ValidateAsync(Fixtures.Config());

        var web = results.Single(r => r.ArtifactName.EndsWith("web.service.json")).Errors.ShouldHaveSingleItem();
        web.ShouldContain("web calls api");
        web.ShouldContain("vpcEgress all-traffic");
        results.Single(r => r.ArtifactName.EndsWith("api.service.json")).Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("private-ranges-only", "its vpcEgress is private-ranges-only")]
    public async Task AConnector_WithPrivateRangesOnly_IsNotEnough(string egress, string reason)
    {
        var results = await ValidateAsync(Config(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1",
            vpcConnector = "projects/shop-prod/locations/europe-west1/connectors/run", vpcEgress = egress
        }));

        results.SelectMany(r => r.Errors).ShouldHaveSingleItem().ShouldContain(reason);
    }

    [Fact]
    public async Task AllTrafficThroughAConnector_IsEnough()
        => (await ValidateAsync(Config(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1",
            vpcConnector = "projects/shop-prod/locations/europe-west1/connectors/run", vpcEgress = "all-traffic"
        }))).SelectMany(r => r.Errors).ShouldBeEmpty();

    [Fact]
    public async Task AllTrafficThroughDirectVpcEgress_IsEnough()
        => (await ValidateAsync(Config(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1", network = "default", vpcEgress = "all-traffic"
        }))).SelectMany(r => r.Errors).ShouldBeEmpty();

    [Fact]
    public async Task InternalIngressAll_NeedsNoVpc()
        => (await ValidateAsync(Config(new
        {
            projectId = "shop-prod", projectNumber = "123456", region = "europe-west1", internalIngress = "all"
        }))).SelectMany(r => r.Errors).ShouldBeEmpty();

    [Fact]
    public async Task Generate_WarnsOnce_WithoutStopping()
    {
        var logger = new ListLogger();
        var generator = new CloudRunManifestGenerator(logger);
        var config = Fixtures.Config();

        await generator.GenerateAsync(Fixtures.Manifest(), config, CloudRunDeploymentTarget.GetConfig(config), "123456", Ct);
        await generator.GenerateAsync(Fixtures.Manifest(), config, CloudRunDeploymentTarget.GetConfig(config), "123456", Ct);

        logger.Warnings.ShouldHaveSingleItem().ShouldContain("web calls api");
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
