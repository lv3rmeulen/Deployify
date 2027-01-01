using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// A container's entrypoint and args from the AppHost reach the Container App: they used to be dropped,
/// so Aspire's Redis, which sets its password in them, ran without one.
/// </summary>
public sealed class AcaCommandTests
{
    private const string Password = "S3cret-pw";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A Redis container with <paramref name="extra"/> (JSON members) and a secret password parameter.</summary>
    private static AspireManifest Manifest(string extra) => JsonSerializer.Deserialize<AspireManifest>($$"""
        {
          "resources": {
            "cache-password": {
              "type": "parameter.v0",
              "value": "{cache-password.inputs.value}",
              "inputs": { "value": { "type": "string", "secret": true } }
            },
            "cache": {
              "type": "container.v0",
              "image": "docker.io/library/redis:8",
              {{extra}}
              "env": { "REDIS_PASSWORD": "{cache-password.value}" },
              "bindings": { "tcp": { "scheme": "tcp", "protocol": "tcp", "transport": "tcp", "targetPort": 6379 } }
            }
          }
        }
        """)!;

    private static EnvironmentConfig Config(bool keyVault = false)
    {
        var config = AcaFixtures.AcaConfig();
        config.Name = "prod";
        config.Parameters["cache-password"] = Password;
        if (keyVault)
        {
            config.Secrets.Backend = SecretBackendType.KeyVault;
            config.Secrets.KeyVault.VaultUri = "https://my-vault.vault.azure.net";
        }

        return config;
    }

    private static AcaTargetConfig Aca(EnvironmentConfig config)
        => ((JsonElement)config.TargetConfig["aca"]!).Deserialize<AcaTargetConfig>(TargetConfigJsonOptions.Default)!;

    private static async Task<(JsonElement Spec, JsonElement Container, string Json)> SpecAsync(string extra, EnvironmentConfig config)
    {
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(Manifest(extra), config, Aca(config), Ct)).Single();
        var json = generator.SpecJson(app, config, Aca(config));
        var spec = JsonDocument.Parse(json).RootElement;
        return (spec, spec.GetProperty("properties").GetProperty("template").GetProperty("containers")[0], json);
    }

    private static string[] Strings(JsonElement container, string name)
        => [.. container.GetProperty(name).EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public async Task AspiresRedis_StartsWithItsPassword()
    {
        // What AddRedis writes to the manifest.
        var (_, container, _) = await SpecAsync("""
            "entrypoint": "/bin/sh",
            "args": ["-c", "redis-server --requirepass $REDIS_PASSWORD"],
            """, Config());

        Strings(container, "command").ShouldBe(["/bin/sh"]);
        Strings(container, "args").ShouldBe(["-c", "redis-server --requirepass $REDIS_PASSWORD"]);
        container.GetProperty("env").EnumerateArray().Single().GetProperty("name").GetString().ShouldBe("REDIS_PASSWORD");
    }

    [Fact]
    public async Task WithoutThem_TheImagesOwnAreKept()
    {
        var (_, container, _) = await SpecAsync("", Config());

        container.TryGetProperty("command", out _).ShouldBeFalse();
        container.TryGetProperty("args", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ReferencesInArgs_AreResolved()
    {
        var (_, container, _) = await SpecAsync("""
            "args": ["--port", "{cache.bindings.tcp.targetPort}"],
            """, Config());

        Strings(container, "args").ShouldBe(["--port", "6379"]);
    }

    [Theory]
    [InlineData("$HOME and ${HOME}", "$HOME and ${HOME}")]
    [InlineData("echo $(date)", "echo $$(date)")]
    [InlineData("kill $$", "kill $$$$")]
    [InlineData("$$(date)", "$$$$(date)")]
    [InlineData("costs 5$", "costs 5$")]
    public void Escape_DoublesOnlyWhatContainerAppsReads(string written, string escaped)
        => AcaManifestGenerator.EscapeReferences(written).ShouldBe(escaped);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnArgumentHoldingASecret_IsAnEnvVarFromASecret(bool keyVault)
    {
        var (spec, container, json) = await SpecAsync("""
            "args": ["--requirepass", "{cache-password.value}"],
            """, Config(keyVault));

        Strings(container, "args").ShouldBe(["--requirepass", "$(DEPLOYIFY_ARG_1)"]);
        container.GetProperty("env").EnumerateArray()
            .Single(e => e.GetProperty("name").GetString() == "DEPLOYIFY_ARG_1")
            .GetProperty("secretRef").GetString().ShouldBe("deployify-arg-1");
        var secret = spec.GetProperty("properties").GetProperty("configuration").GetProperty("secrets").EnumerateArray()
            .Single(s => s.GetProperty("name").GetString() == "deployify-arg-1");
        if (keyVault)
        {
            secret.TryGetProperty("keyVaultUrl", out _).ShouldBeTrue();
            json.ShouldNotContain(Password);
        }
        else
        {
            secret.GetProperty("value").GetString().ShouldBe(Password);
        }
    }

    [Fact]
    public async Task ARunOnceJob_GetsThemToo()
    {
        using var dir = new AcaFixtures.TempDir();
        var config = Config();
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(Manifest("""
            "entrypoint": "/bin/migrate",
            "args": ["up"],
            """), config, Aca(config), Ct)).Single();

        var path = await generator.WriteJobSpecAsync(app, config, Aca(config), dir.Path, System.TimeSpan.FromMinutes(5), Ct);

        var container = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct)).RootElement
            .GetProperty("properties").GetProperty("template").GetProperty("containers")[0];
        Strings(container, "command").ShouldBe(["/bin/migrate"]);
        Strings(container, "args").ShouldBe(["up"]);
    }

    [Fact]
    public async Task ThePlaceholderOfANewApp_KeepsItsOwnCommand()
    {
        using var dir = new AcaFixtures.TempDir();
        var (_, _, json) = await SpecAsync("""
            "entrypoint": "/bin/sh",
            "args": ["-c", "redis-server"],
            """, Config());
        var specPath = Path.Combine(dir.Path, "cache.containerapp.json");
        await File.WriteAllTextAsync(specPath, json, Ct);

        var path = await AcaDeploymentTarget.WritePlaceholderSpecAsync(specPath, "cache", job: false, Ct);
        var placeholder = await File.ReadAllTextAsync(path, Ct);
        File.Delete(path);

        placeholder.ShouldNotContain("\"command\"");
        placeholder.ShouldNotContain("\"args\"");
    }

    [Fact]
    public async Task ChangedArgs_ChangeTheSpecHash()
    {
        var (_, _, before) = await SpecAsync("""
            "args": ["--maxmemory", "100mb"],
            """, Config());
        var (_, _, after) = await SpecAsync("""
            "args": ["--maxmemory", "200mb"],
            """, Config());

        AcaFingerprint.Spec(after).ShouldNotBe(AcaFingerprint.Spec(before));
    }

    [Fact]
    public async Task PlainEnvValues_ReachTheAppAsWritten()
    {
        var manifest = Manifest("");
        manifest.Resources["cache"].Env!["PATTERN"] = "$(HOSTNAME) $$ $1";
        var config = Config();
        var generator = new AcaManifestGenerator();
        var app = (await generator.GenerateAsync(manifest, config, Aca(config), Ct)).Single();

        // explain shows the value itself; only the spec has it escaped.
        app.Env["PATTERN"].ShouldBe("$(HOSTNAME) $$ $1");
        var env = JsonDocument.Parse(generator.SpecJson(app, config, Aca(config))).RootElement
            .GetProperty("properties").GetProperty("template").GetProperty("containers")[0].GetProperty("env");
        env.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "PATTERN")
            .GetProperty("value").GetString().ShouldBe("$$(HOSTNAME) $$$$ $1");
    }

    [Fact]
    public async Task SecretValues_AreNotEscaped()
    {
        // Container Apps passes on what a secretRef holds without expanding it.
        var config = Config();
        config.Parameters["cache-password"] = "pa$$(w)rd";

        var (spec, _, _) = await SpecAsync("", config);

        spec.GetProperty("properties").GetProperty("configuration").GetProperty("secrets")[0]
            .GetProperty("value").GetString().ShouldBe("pa$$(w)rd");
    }
}
