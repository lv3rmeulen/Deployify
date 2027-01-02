using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>The Aspire Dashboard that <c>deployDashboard</c> adds keeps telemetry in memory, so it runs one replica.</summary>
public sealed class AcaDashboardTests
{
    [Theory]
    [InlineData("""{ "minReplicas": 0, "maxReplicas": 5 }""", null, 1, 1)]
    [InlineData("""{ "minReplicas": 2 }""", null, 1, 1)]
    [InlineData("""{ "services": { "aspire-dashboard": { "minReplicas": 0 } } }""", null, 0, 1)]
    [InlineData("{}", 0, 0, 0)] // stopped for now
    public async Task Dashboard_RunsOneReplica_UnlessItIsToldOtherwise(string aca, int? count, int min, int max)
    {
        var config = AcaFixtures.AcaConfig();
        config.DeployDashboard = true;
        if (count is not null)
        {
            config.ServiceOverrides[AspireDashboard.ResourceName] = new ServiceOverride { Count = count };
        }

        var cfg = JsonSerializer.Deserialize<AcaTargetConfig>(aca, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var apps = await new AcaManifestGenerator().GenerateAsync(
            AcaFixtures.SingleService("api").WithDashboardIfEnabled(config), config, cfg, TestContext.Current.CancellationToken);

        var dashboard = apps.Single(a => a.Name == AspireDashboard.ResourceName);
        (dashboard.MinReplicas, dashboard.MaxReplicas).ShouldBe((min, max));
        apps.Single(a => a.Name == "api").MaxReplicas.ShouldBe(cfg.MaxReplicas);
    }
}
