using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Target.Kubernetes;
using Deployify.Tests.Shared;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.OpenShift.Tests;

/// <summary>
/// A Route is only deployed once a router admits it: one refused (an older Route elsewhere holds the
/// host) serves nothing, while kubectl apply and the pods look fine.
/// </summary>
public sealed class OpenShiftRouteAdmissionTests
{
    private const string Host = "api.apps.shop.example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A Route as OpenShift returns it, with one status entry per router that answered.</summary>
    private static ProcessResult Route(params (string Host, string Status, string? Reason)[] routers)
        => new(0, JsonSerializer.Serialize(new
        {
            spec = new { host = Host },
            status = new
            {
                ingress = routers.Select(r => new
                {
                    host = r.Host,
                    routerName = "default",
                    conditions = new[]
                    {
                        new
                        {
                            type = "Admitted",
                            status = r.Status,
                            reason = r.Reason,
                            message = r.Reason is null ? null : $"route api already exposes {r.Host} and is older"
                        }
                    }
                })
            }
        }), "");

    /// <summary>Answers each read of the api Route with the next of <paramref name="answers"/>, then the last one.</summary>
    private static FakeProcessRunner Kubectl(out Func<int> reads, params ProcessResult[] answers)
    {
        var count = 0;
        reads = () => count;
        return new FakeProcessRunner().When(
            spec => spec.Args.Take(3).SequenceEqual(["get", "route", "api"]),
            _ => answers[Math.Min(count++, answers.Length - 1)]);
    }

    private static (OpenShiftDeploymentTarget Target, CapturingLoggers Loggers) Target(FakeProcessRunner kubectl)
    {
        var loggers = new CapturingLoggers();
        var target = new OpenShiftDeploymentTarget(Substitute.For<IPublisher>(), loggers, kubectl);
        target.Kubernetes.RoutePollDelay = (_, _) => Task.CompletedTask;
        return (target, loggers);
    }

    private static async Task<IReadOnlyList<DeploymentResult>> ApplyAsync(OpenShiftDeploymentTarget target, TempDir dir)
    {
        var config = Fixtures.Config(new { routes = new { baseDomain = "apps.shop.example.com" } });
        await target.PlanAsync(Fixtures.Manifest(), config, dir.Path, Ct);
        return await target.ApplyAsync(Fixtures.Manifest(), config, dir.Path, Ct);
    }

    [Fact]
    public async Task ARouteAnotherNamespaceAlreadyServes_FailsTheService_AndSaysHowToFixIt()
    {
        using var dir = new TempDir();
        var (target, _) = Target(Kubectl(out _, Route((Host, "False", "HostAlreadyClaimed"))));

        var results = await ApplyAsync(target, dir);

        var api = results.Single(r => r.ServiceName == "api");
        api.Success.ShouldBeFalse();
        api.Error.ShouldNotBeNull();
        api.Error.ShouldContain($"refused the Route of 'api' for {Host}");
        api.Error.ShouldContain("HostAlreadyClaimed");
        api.Error.ShouldContain("kubernetes.ingressHostSuffix");
        // A service without a Route has nothing to wait for.
        results.Single(r => r.ServiceName == "redis").Success.ShouldBeTrue();
    }

    [Fact]
    public async Task ARouteIsWaitedFor_UntilARouterAdmitsItsCurrentHost()
    {
        using var dir = new TempDir();
        var kubectl = Kubectl(out var reads,
            Route(),                                                     // no router has answered yet
            Route(("api.old.example.com", "True", null)),                // the old host's answer, stale
            Route(("api.old.example.com", "True", null), (Host, "True", null)));
        var (target, loggers) = Target(kubectl);

        var results = await ApplyAsync(target, dir);

        results.ShouldAllBe(r => r.Success);
        reads().ShouldBe(3);
        loggers.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task OneRouterAdmittingIt_IsEnough()
    {
        using var dir = new TempDir();
        var (target, _) = Target(Kubectl(out _, Route((Host, "False", "RouteNotAdmitted"), (Host, "True", null))));

        (await ApplyAsync(target, dir)).ShouldAllBe(r => r.Success);
    }

    [Fact]
    public async Task WhenNoRouterAnswers_TheDeployCarriesOn_WithAWarning()
    {
        using var dir = new TempDir();
        var (target, loggers) = Target(Kubectl(out var reads, Route()));

        var results = await ApplyAsync(target, dir);

        results.ShouldAllBe(r => r.Success);
        reads().ShouldBe((int)(KubernetesRouteAdmission.Timeout / KubernetesRouteAdmission.Interval));
        loggers.Warnings.ShouldContain(w => w.Contains("No OpenShift router has admitted the Route of api"));
    }

    [Fact]
    public async Task AHealthGatedRollout_FailsTheServiceToo()
    {
        using var dir = new TempDir();
        var (target, _) = Target(Kubectl(out _, Route((Host, "False", "HostAlreadyClaimed"))));
        var config = Fixtures.Config(new { routes = new { baseDomain = "apps.shop.example.com" } });
        await target.PlanAsync(Fixtures.Manifest(), config, dir.Path, Ct);

        var applied = await target.ApplyServiceAsync(Fixtures.Manifest(), config, dir.Path, "api", Ct);

        applied.Success.ShouldBeFalse();
        applied.Error!.ShouldContain("HostAlreadyClaimed");
    }
}
