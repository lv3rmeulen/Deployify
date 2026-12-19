using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.Radius.Tests;

public sealed class RadiusAppGeneratorTests
{
    private static async Task<GeneratedApp> GenerateAsync(AspireManifest? manifest = null, EnvironmentConfig? config = null)
    {
        config ??= RadiusFixtures.Config();
        return await new RadiusAppGenerator().GenerateAsync(
            manifest ?? RadiusFixtures.Manifest(), config, RadiusTargetConfig.From(config), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Every_workload_becomes_a_container_with_its_image()
    {
        var app = await GenerateAsync();

        app.Problems.ShouldBeEmpty();
        app.ApplicationName.ShouldBe("deployify-prod");
        app.Containers.Select(c => c.Name).ShouldBe(["api", "cache"]);
        app.Containers.Single(c => c.Name == "api").Image.ShouldBe("registry.example.com/shop/api:1.0");
        app.Containers.Single(c => c.Name == "cache").Image.ShouldBe("docker.io/library/redis:7");
    }

    [Fact]
    public async Task Placeholders_resolve_to_service_names_and_container_ports()
    {
        var app = await GenerateAsync();

        app.Containers.Single(c => c.Name == "api").PlainEnv["ConnectionStrings__cache"].ShouldBe("cache:6379");
        app.Unresolved.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_bicep_declares_the_application_containers_and_a_gateway_for_the_external_service()
    {
        var bicep = (await GenerateAsync()).ToBicep();

        bicep.ShouldContain("extension radius");
        bicep.ShouldContain("resource app 'Applications.Core/applications@2023-10-01-preview'");
        bicep.ShouldContain("name: 'deployify-prod'");
        bicep.ShouldContain("resource c_api 'Applications.Core/containers@2023-10-01-preview'");
        bicep.ShouldContain("image: 'registry.example.com/shop/api:1.0'");
        bicep.ShouldContain("http: { containerPort: 8080, protocol: 'TCP' }");
        bicep.ShouldContain("ConnectionStrings__cache: { value: 'cache:6379' }");
        bicep.ShouldContain("resource gateway 'Applications.Core/gateways@2023-10-01-preview'");
        bicep.ShouldContain("{ path: '/', destination: 'http://api:8080' }");
    }

    [Fact]
    public async Task A_service_with_no_external_binding_gets_no_gateway_route()
    {
        var bicep = (await GenerateAsync()).ToBicep();

        bicep.ShouldNotContain("http://cache");
        bicep.ShouldNotContain("secretStores");
    }

    [Fact]
    public async Task Replicas_come_from_the_override_then_the_service_setting_then_the_default()
    {
        var config = RadiusFixtures.Config("""{ "DefaultReplicas": 2, "Services": { "api": { "Replicas": 4 } } }""");
        config.ServiceOverrides["cache"] = new ServiceOverride { Count = 3 };

        var app = await GenerateAsync(config: config);

        app.Containers.Single(c => c.Name == "api").Replicas.ShouldBe(4);
        app.Containers.Single(c => c.Name == "cache").Replicas.ShouldBe(3);
        app.ToBicep().ShouldContain("{ kind: 'manualScaling', replicas: 4 }");
    }

    [Fact]
    public async Task A_health_check_path_becomes_a_readiness_probe()
    {
        var config = RadiusFixtures.Config("""{ "Services": { "api": { "HealthCheckPath": "/health" } } }""");

        var bicep = (await GenerateAsync(config: config)).ToBicep();

        bicep.ShouldContain("readinessProbe: {");
        bicep.ShouldContain("path: '/health'");
    }

    [Fact]
    public async Task Two_external_services_share_the_gateway_with_the_second_on_its_own_prefix()
    {
        var manifest = RadiusFixtures.Manifest();
        manifest.Resources["admin"] = new AspireResource
        {
            Type = "project.v0",
            Path = "Admin/Admin.csproj",
            Bindings = new System.Collections.Generic.Dictionary<string, AspireBinding>
            {
                ["http"] = new() { Scheme = "http", Protocol = "tcp", ContainerPort = 9090, IsExternal = true }
            }
        };

        var app = await GenerateAsync(manifest);

        app.Problems.ShouldBeEmpty();
        var bicep = app.ToBicep();
        bicep.ShouldContain("{ path: '/', destination: 'http://api:8080' }");
        bicep.ShouldContain("{ path: '/admin', destination: 'http://admin:9090' }");
    }

    [Fact]
    public async Task An_invalid_application_name_is_a_problem()
    {
        var config = RadiusFixtures.Config("""{ "ApplicationName": "Not Valid" }""");

        var app = await GenerateAsync(config: config);

        app.Problems.ShouldContain(p => p.Contains("Application name 'Not Valid' isn't valid"));
    }

    [Fact]
    public async Task Names_that_collide_after_cleaning_are_a_problem()
    {
        var manifest = RadiusFixtures.Manifest();
        manifest.Resources["My_Cache"] = new AspireResource { Type = "container.v0", Image = "docker.io/library/redis:7" };
        manifest.Resources["my-cache"] = new AspireResource { Type = "container.v0", Image = "docker.io/library/redis:7" };

        var app = await GenerateAsync(manifest);

        app.Problems.ShouldContain(p => p.Contains("both become container 'my-cache'"));
    }

    [Fact]
    public async Task Write_creates_the_bicep_file_and_a_bicepconfig_once()
    {
        var directory = Path.Combine(Path.GetTempPath(), "deployify-radius-test-" + Path.GetRandomFileName());
        try
        {
            var config = RadiusFixtures.Config();
            var cfg = RadiusTargetConfig.From(config);
            var app = await GenerateAsync(config: config);

            var first = await RadiusAppGenerator.WriteAsync(app, cfg, directory, TestContext.Current.CancellationToken);
            var second = await RadiusAppGenerator.WriteAsync(app, cfg, directory, TestContext.Current.CancellationToken);

            first.Select(Path.GetFileName).ShouldBe(["deployify-prod.bicep", "bicepconfig.json"]);
            second.Select(Path.GetFileName).ShouldBe(["deployify-prod.bicep"]);
            File.ReadAllText(Path.Combine(directory, "bicepconfig.json")).ShouldContain("biceptypes.azurecr.io/radius");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it\\'s'")]
    [InlineData("a\\b", "'a\\\\b'")]
    [InlineData("line\nbreak", "'line\\nbreak'")]
    [InlineData("${notInterpolated}", "'\\${notInterpolated}'")]
    public void Bicep_strings_are_escaped(string value, string expected)
        => Bicep.Str(value).ShouldBe(expected);

    [Theory]
    [InlineData("api", "api")]
    [InlineData("My_Service", "my-service")]
    [InlineData("9lives", "r-9lives")]
    public void Names_are_made_valid(string name, string expected)
    {
        Names.Resource(name).ShouldBe(expected);
        Names.IsValid(expected).ShouldBeTrue();
    }

    [Fact]
    public void Secrets_are_parameters_in_the_bicep_and_values_only_in_the_parameters_file()
    {
        var app = new GeneratedApp
        {
            ApplicationName = "shop",
            Namespace = null,
            BicepExtension = "extension radius",
            GatewayHostname = null,
            Containers =
            [
                new GeneratedContainer
                {
                    Resource = "api",
                    Name = "api",
                    Image = "api:1",
                    SecretEnv = new(System.StringComparer.Ordinal) { ["DB_PASSWORD"] = "secret_0" }
                }
            ],
            Secrets = new System.Collections.Generic.Dictionary<string, string> { ["secret_0"] = "hunter2" },
            Problems = [],
            Warnings = [],
            Unresolved = []
        };

        var bicep = app.ToBicep();

        bicep.ShouldContain("@secure()");
        bicep.ShouldContain("param secret_0 string");
        bicep.ShouldContain("DB_PASSWORD: { value: secret_0 }");
        bicep.ShouldContain("secretRef: { source: secrets_api.id, key: 'DB_PASSWORD' }");
        bicep.ShouldNotContain("hunter2");
        app.ToParametersJson().ShouldContain("hunter2");
    }
}
