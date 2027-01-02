using System.Linq;
using System.Threading.Tasks;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Deployify.Target.Host.Tests;

/// <summary>The AppHost's <c>WithReplicas</c>, which the host target can't run.</summary>
public sealed class HostReplicaTests
{
    [Theory]
    [InlineData(3, true)]
    [InlineData(1, false)]
    public async Task Replicas_AreWarnedAbout(int replicas, bool warns)
    {
        using var log = new WarningLoggers();

        await new HostDeploymentTarget(log.CreateLogger<HostDeploymentTarget>()).GenerateAsync(
            Fixtures.Manifest().WithReplicas("api", replicas), Fixtures.Config(), Fixtures.TempDir(), TestContext.Current.CancellationToken);

        log.Warnings.Any(w => w.Contains("doesn't run the 3 replicas")).ShouldBe(warns);
    }
}
