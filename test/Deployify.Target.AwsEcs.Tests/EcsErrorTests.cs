using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AwsEcs.Tests;

/// <summary>An AWS CLI that fails is an error, never an empty cluster.</summary>
public sealed class EcsErrorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Expired = "An error occurred (ExpiredTokenException) when calling the ListServices operation: The security token included in the request is expired";

    private static FakeProcessRunner ExpiredCredentials()
        => new() { Default = new ProcessResult(254, "", Expired) };

    private static EcsDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<EcsDeploymentTarget>.Instance) { Runner = fake };

    [Fact]
    public async Task Plan_Fails_WithTheAwsCliError()
    {
        using var dir = new EcsFixtures.TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(ExpiredCredentials()).PlanAsync(EcsFixtures.SingleService("api"), EcsFixtures.EcsConfig(), dir.Path, Ct));

        ex.Message.ShouldContain("ExpiredTokenException");
    }

    [Fact]
    public async Task Diff_Fails_WithTheAwsCliError()
    {
        using var dir = new EcsFixtures.TempDir();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => Target(ExpiredCredentials()).DiffAsync(EcsFixtures.SingleService("api"), EcsFixtures.EcsConfig(), dir.Path, Ct));

        ex.Message.ShouldContain("ExpiredTokenException");
    }

    [Fact]
    public async Task Deploy_Fails_WithTheListError_InsteadOfTryingToCreateAServiceThatExists()
    {
        var fake = ExpiredCredentials();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => new EcsCliClient(new EcsTargetConfig(), NullLogger.Instance, fake).UpsertServiceAsync("api", "arn:td:1", 1, Ct));

        ex.Message.ShouldContain("ExpiredTokenException");
        fake.Calls.ShouldNotContain(c => c.Args.Contains("create-service"));
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowed()
    {
        using var dir = new EcsFixtures.TempDir();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(
            () => Target(new FakeProcessRunner()).PlanAsync(EcsFixtures.SingleService("api"), EcsFixtures.EcsConfig(), dir.Path, cts.Token));
    }
}
