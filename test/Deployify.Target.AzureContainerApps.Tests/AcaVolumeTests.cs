using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// Volumes: a Container App keeps nothing on its own disk, so they are refused unless the environment
/// says to keep them on Azure Files shares, or that losing them is fine.
/// </summary>
public sealed class AcaVolumeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ManifestJson = """
        {
          "resources": {
            "cache": {
              "type": "container.v0",
              "image": "docker.io/library/redis:7",
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } },
              "volumes": [
                { "name": "cache-data", "target": "/data", "readOnly": false },
                { "target": "/seed", "readOnly": true }
              ],
              "bindMounts": [ { "source": "./redis.conf", "target": "/usr/local/etc/redis/redis.conf", "readOnly": true } ]
            },
            "api": {
              "type": "project.v0",
              "path": "Api/Api.csproj",
              "bindings": { "http": { "scheme": "http", "protocol": "tcp", "transport": "http", "targetPort": 8080 } }
            }
          }
        }
        """;

    private static AspireManifest Manifest() => JsonSerializer.Deserialize<AspireManifest>(ManifestJson)!;

    private static EnvironmentConfig Config(string name = "prod", object? volumes = null, string? storageAccount = null)
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = name;
        var aca = JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object?>>(((JsonElement)config.TargetConfig["aca"]!).GetRawText())!;
        if (volumes is not null)
        {
            aca["volumes"] = volumes;
        }

        if (storageAccount is not null)
        {
            aca["storageAccount"] = storageAccount;
        }

        config.TargetConfig["aca"] = JsonSerializer.SerializeToElement(aca);
        return config;
    }

    private static AcaDeploymentTarget Target(FakeProcessRunner fake)
        => new(Substitute.For<IPublisher>(), NullLogger<AcaDeploymentTarget>.Instance) { Runner = fake };

    private static FakeProcessRunner Azure()
        => new FakeProcessRunner()
            .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
            .When(["containerapp", "create"], new ProcessResult(0, """{"id":"/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/x"}""", ""))
            .When(["share-rm", "exists"], new ProcessResult(0, "false\n", ""))
            .When(["account", "keys", "list"], new ProcessResult(0, "s3cretKey==\n", ""));

    private static async Task<JsonElement> SpecAsync(AcaFixtures.TempDir dir, string service)
        => JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir.Path, $"{service}.containerapp.json"), Ct)).RootElement.Clone();

    // ── Refused by default ────────────────────────────────────────────────────

    [Fact]
    public async Task ByDefault_PlanStops_InsteadOfLosingTheData()
    {
        using var dir = new AcaFixtures.TempDir();

        var ex = await Should.ThrowAsync<System.InvalidOperationException>(
            () => Target(Azure()).PlanAsync(Manifest(), Config(), dir.Path, Ct));

        ex.Message.ShouldContain("cache has volumes");
        ex.Message.ShouldContain("aca.volumes");
        ex.Message.ShouldContain("AzureFiles");
    }

    [Fact]
    public async Task ByDefault_GenerateStops_AndValidateReportsIt()
    {
        using var dir = new AcaFixtures.TempDir();
        var target = Target(Azure());

        await Should.ThrowAsync<System.InvalidOperationException>(() => target.GenerateAsync(Manifest(), Config(), dir.Path, Ct));

        var results = await target.ValidateAsync(Manifest(), Config(), dir.Path, Ct);
        results.Single(r => r.ArtifactName.EndsWith("cache.containerapp.json")).Errors.ShouldContain(e => e.Contains("has volumes"));
        results.Single(r => r.ArtifactName.EndsWith("api.containerapp.json")).Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("shopfiles")]
    public async Task AMissingStorageAccount_IsCreatedOnce_BeforeItsShares(string? named)
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Azure().When(["storage", "account", "show"], new ProcessResult(3, "", "(ResourceNotFound) was not found"))
            .When(["storage", "account", "check-name"], new ProcessResult(0, "true\n", ""));
        var target = Target(fake);
        var config = Config(volumes: "AzureFiles", storageAccount: named);
        await target.PlanAsync(Manifest(), config, dir.Path, Ct);
        fake.Calls.ShouldNotContain(c => c.Args.Contains("storage"), "plan creates nothing");

        (await target.ApplyAsync(Manifest(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);

        var create = fake.Single("storage", "account", "create").Args.ToList();
        var name = create[create.IndexOf("--name") + 1];
        name.ShouldMatch(named ?? "^deployify[a-f0-9]{13}$");
        string.Join(' ', create).ShouldContain("--allow-blob-public-access false --allow-shared-key-access true");
        fake.Calls.FindIndex(c => c.Args.Contains("share-rm")).ShouldBeGreaterThan(fake.Calls.FindIndex(c => c.Args.SequenceEqual(create)));
        fake.Calls.Where(c => c.Args.Contains("--storage-account")).ShouldAllBe(c => c.Args.Contains(name));
    }

    [Fact]
    public async Task AStorageAccountSomewhereElse_IsAnError_ThatSaysWhatToSet()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Azure().When(["storage", "account", "show"], new ProcessResult(3, "", "(ResourceNotFound) was not found"))
            .When(["storage", "account", "check-name"], new ProcessResult(0, "false\n", ""));
        var target = Target(fake);
        var config = Config(volumes: "AzureFiles", storageAccount: "shopfiles");
        await target.PlanAsync(Manifest(), config, dir.Path, Ct);

        (await target.ApplyAsync(Manifest(), config, dir.Path, Ct)).Single(r => !r.Success).Error!.ShouldContain("aca.storageAccountResourceGroup");

        fake.Calls.ShouldNotContain(c => c.Args.Contains("storage") && c.Args.Contains("create"));
    }

    [Fact]
    public void AnAccountDeployifyNames_IsTheSameForEveryEnvironmentOfAResourceGroup()
    {
        string Account(string subscription, string group, string environment)
            => AcaVolumes.Account(new AcaTargetConfig { SubscriptionId = subscription, ResourceGroup = group, DeployifyEnvironment = environment });

        Account("s", "shop", "prod").ShouldBe(Account("S", "Shop", "pr-42"));
        Account("s", "shop", "prod").ShouldNotBe(Account("s", "other", "prod"));
        Account("s", "shop", "prod").Length.ShouldBeLessThanOrEqualTo(24);
    }

    // ── Ephemeral ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ephemeral_MountsAnEmptyDirPerVolume()
    {
        using var dir = new AcaFixtures.TempDir();

        await Target(Azure()).PlanAsync(Manifest(), Config(volumes: "Ephemeral"), dir.Path, Ct);

        var spec = await SpecAsync(dir, "cache");
        var template = spec.GetProperty("properties").GetProperty("template");
        template.GetProperty("volumes").EnumerateArray().Select(v => v.GetProperty("storageType").GetString()).ShouldBe(["EmptyDir", "EmptyDir"]);
        template.GetProperty("containers")[0].GetProperty("volumeMounts").EnumerateArray()
            .Select(m => $"{m.GetProperty("volumeName").GetString()}:{m.GetProperty("mountPath").GetString()}")
            .ShouldBe(["cache-data:/data", "cache-volume-2:/seed"]);
    }

    // ── Azure Files ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AzureFiles_MountsAShareOfThisEnvironment()
    {
        using var dir = new AcaFixtures.TempDir();

        await Target(Azure()).PlanAsync(Manifest(), Config(volumes: "AzureFiles", storageAccount: "shopfiles"), dir.Path, Ct);

        var volumes = (await SpecAsync(dir, "cache")).GetProperty("properties").GetProperty("template").GetProperty("volumes");
        volumes[0].GetProperty("storageType").GetString().ShouldBe("AzureFile");
        volumes[0].GetProperty("storageName").GetString().ShouldBe("prod-cache-data");
    }

    [Fact]
    public void Shares_AreNamedPerDeployifyEnvironment_SoAPrEnvironmentNeverUsesItsBasesData()
    {
        var volume = new AcaVolume("cache-data", "/data", false);

        AcaVolumes.ShareName(new AcaTargetConfig { DeployifyEnvironment = "prod" }, volume).ShouldBe("prod-cache-data");
        AcaVolumes.ShareName(new AcaTargetConfig { DeployifyEnvironment = "pr-42" }, volume).ShouldBe("pr-42-cache-data");
    }

    [Fact]
    public void LongNames_FitAzuresLimits()
    {
        var volume = new AcaVolume("apphost-0f1e2d3c4b-orders-postgres-data-volume", "/data", false);
        var cfg = new AcaTargetConfig { DeployifyEnvironment = "preview-feature-branch-with-a-long-name" };

        var share = AcaVolumes.ShareName(cfg, volume);
        var storage = AcaVolumes.StorageName(cfg, volume);

        share.Length.ShouldBeLessThanOrEqualTo(63);
        storage.Length.ShouldBeLessThanOrEqualTo(32);
        share.ShouldMatch("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$");
        storage.ShouldMatch("^[a-z0-9]([a-z0-9-]*[a-z0-9])?$");
        share.ShouldNotContain("--");
    }

    [Fact]
    public async Task Apply_CreatesAndRegistersTheShares_BeforeTheApp_WithoutLoggingTheKey()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Azure();
        var target = Target(fake);
        var config = Config(volumes: "AzureFiles", storageAccount: "shopfiles");
        await target.PlanAsync(Manifest(), config, dir.Path, Ct);

        var results = await target.ApplyAsync(Manifest(), config, dir.Path, Ct);

        results.ShouldAllBe(r => r.Success);
        fake.Calls.Where(c => c.Args.Contains("share-rm") && c.Args.Contains("create"))
            .Select(c => c.Args[c.Args.ToList().IndexOf("--name") + 1])
            .ShouldBe(["prod-cache-data", "prod-cache-volume-2"]);

        var registrations = fake.Calls.Where(c => c.Args.Contains("storage") && c.Args.Contains("set")).ToList();
        registrations.Count.ShouldBe(2);
        registrations.ShouldAllBe(c => c.Sensitive);
        registrations.Select(c => c.Args[c.Args.ToList().IndexOf("--access-mode") + 1]).ShouldBe(["ReadWrite", "ReadOnly"]);
        registrations[0].Args.ShouldContain("s3cretKey==");
        fake.Calls.Where(c => c.Args.Contains("keys")).ShouldAllBe(c => c.Sensitive);

        var lastRegistration = fake.Calls.FindLastIndex(c => c.Args.Contains("storage") && c.Args.Contains("set"));
        var create = fake.Calls.FindIndex(c => c.Args.Take(2).SequenceEqual(["containerapp", "create"]));
        lastRegistration.ShouldBeLessThan(create);
    }

    [Fact]
    public async Task Apply_LeavesAShareThatExists()
    {
        using var dir = new AcaFixtures.TempDir();
        var fake = Azure().When(["share-rm", "exists"], new ProcessResult(0, "true\n", ""));
        var target = Target(fake);
        var config = Config(volumes: "AzureFiles", storageAccount: "shopfiles");
        await target.PlanAsync(Manifest(), config, dir.Path, Ct);

        (await target.ApplyAsync(Manifest(), config, dir.Path, Ct)).ShouldAllBe(r => r.Success);

        fake.Calls.ShouldNotContain(c => c.Args.Contains("share-rm") && c.Args.Contains("create"));
    }

    // ── Bind mounts ───────────────────────────────────────────────────────────

    [Fact]
    public async Task BindMounts_AreLeftOut_WithAWarning()
    {
        using var dir = new AcaFixtures.TempDir();
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<AcaDeploymentTarget>>();
        var target = new AcaDeploymentTarget(Substitute.For<IPublisher>(), logger) { Runner = Azure() };

        await target.PlanAsync(Manifest(), Config(volumes: "Ephemeral"), dir.Path, Ct);

        logger.ReceivedCalls().ShouldContain(c => c.GetArguments().Any(a => a != null && a.ToString()!.Contains("bind mounts")));
        (await SpecAsync(dir, "cache")).GetRawText().ShouldNotContain("redis.conf");
    }
}
