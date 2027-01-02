using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>
/// Which HTTP binding the ingress serves, with which transport, and how the other HTTP bindings are reached.
/// </summary>
public sealed class AcaHttpBindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Dictionary<string, JsonElement>> SpecsAsync(AspireManifest manifest, AcaTargetConfig? cfg = null)
    {
        using var dir = new AcaFixtures.TempDir();
        cfg ??= new AcaTargetConfig { SubscriptionId = "s" };
        var config = AcaFixtures.AcaConfig();
        var generator = new AcaManifestGenerator();
        var result = new Dictionary<string, JsonElement>();
        foreach (var app in await generator.GenerateAsync(manifest, config, cfg, Ct))
        {
            var path = await generator.WriteAppSpecAsync(app, config, cfg, dir.Path, Ct);
            result[app.Name] = JsonDocument.Parse(await File.ReadAllTextAsync(path, Ct)).RootElement.Clone();
        }

        return result;
    }

    private static JsonElement Ingress(JsonElement spec) => spec.GetProperty("properties").GetProperty("configuration").GetProperty("ingress");

    private static int[] AdditionalPorts(JsonElement spec)
        => Ingress(spec).TryGetProperty("additionalPortMappings", out var extra)
            ? [.. extra.EnumerateArray().Select(e => e.GetProperty("targetPort").GetInt32())]
            : [];

    private static string Env(JsonElement spec, string name)
        => spec.GetProperty("properties").GetProperty("template").GetProperty("containers")[0].GetProperty("env")
            .EnumerateArray().Single(e => e.GetProperty("name").GetString() == name).GetProperty("value").GetString()!;

    private static AspireBinding Http(int port, string scheme = "http", string? transport = null, bool external = false)
        => new() { ContainerPort = port, Scheme = scheme, Protocol = "tcp", Transport = transport ?? scheme, IsExternal = external };

    private static AspireManifest Manifest(Dictionary<string, AspireBinding> bindings) => new()
    {
        Resources = new Dictionary<string, AspireResource>
        {
            ["api"] = new() { Type = "project.v0", Path = "Api/Api.csproj", Bindings = bindings },
            ["web"] = new()
            {
                Type = "project.v0", Path = "Web/Web.csproj",
                Env = new Dictionary<string, string>
                {
                    ["API"] = "{api.bindings.http.url}",
                    ["API_HTTPS"] = "{api.bindings.https.url}",
                    ["API_MANAGEMENT"] = "{api.bindings.management.url}",
                    ["API_MANAGEMENT_PORT"] = "{api.bindings.management.port}"
                },
                Bindings = new Dictionary<string, AspireBinding> { ["http"] = Http(8080, external: true) }
            }
        }
    };

    [Fact]
    public async Task Http2Binding_GetsHttp2Transport_AndOthersAuto()
    {
        var specs = await SpecsAsync(Manifest(new() { ["http"] = Http(8080, transport: "http2") }));

        Ingress(specs["api"]).GetProperty("transport").GetString().ShouldBe("http2");
        Ingress(specs["web"]).GetProperty("transport").GetString().ShouldBe("auto");
    }

    [Fact]
    public async Task HttpsNextToHttp_IsServedByTheIngress_NotAnExtraPort()
    {
        var specs = await SpecsAsync(Manifest(new() { ["http"] = Http(8080), ["https"] = Http(8443, "https") }));

        Ingress(specs["api"]).GetProperty("targetPort").GetInt32().ShouldBe(8080);
        AdditionalPorts(specs["api"]).ShouldBeEmpty();
        Env(specs["web"], "API_HTTPS").ShouldBe("http://api");
    }

    [Fact]
    public async Task AnotherHttpBinding_IsAnAdditionalPort_ReachedOnItsOwnPort()
    {
        var specs = await SpecsAsync(Manifest(new()
        {
            ["http"] = Http(8080), ["https"] = Http(8443, "https"), ["management"] = Http(9000), ["metrics"] = new() { ContainerPort = 9090, Protocol = "tcp" }
        }));

        Ingress(specs["api"]).GetProperty("targetPort").GetInt32().ShouldBe(8080);
        AdditionalPorts(specs["api"]).ShouldBe([9000, 9090]);
        Env(specs["web"], "API").ShouldBe("http://api");
        Env(specs["web"], "API_MANAGEMENT").ShouldBe("http://api:9000");
        Env(specs["web"], "API_MANAGEMENT_PORT").ShouldBe("9000");
    }

    [Fact]
    public async Task HttpBindingsOnTheSamePort_AreOneMapping()
    {
        var specs = await SpecsAsync(Manifest(new() { ["http"] = Http(8080), ["management"] = Http(8080) }));

        AdditionalPorts(specs["api"]).ShouldBeEmpty();
        Env(specs["web"], "API_MANAGEMENT").ShouldBe("http://api");
    }

    [Fact]
    public async Task TheExternalBinding_IsTheIngress_WhenTheFirstIsInternal()
    {
        var specs = await SpecsAsync(Manifest(new() { ["management"] = Http(9000), ["http"] = Http(8080, external: true) }));

        var ingress = Ingress(specs["api"]);
        ingress.GetProperty("targetPort").GetInt32().ShouldBe(8080);
        ingress.GetProperty("external").GetBoolean().ShouldBeTrue();
        AdditionalPorts(specs["api"]).ShouldBe([9000]);
        Env(specs["web"], "API").ShouldBe("{api.bindings.http.url}", "a public app is called at its full address, and nobody asked Azure for that here");
        Env(specs["web"], "API_MANAGEMENT").ShouldBe("http://api:9000");
    }

    [Fact]
    public async Task WithInternalIngress_TheFirstPlainBinding_IsTheIngress()
    {
        var specs = await SpecsAsync(Manifest(new() { ["management"] = Http(9000), ["http"] = Http(8080, external: true) }),
            new AcaTargetConfig { SubscriptionId = "s", IngressType = AcaIngressType.Internal });

        Ingress(specs["api"]).GetProperty("targetPort").GetInt32().ShouldBe(9000);
        Ingress(specs["api"]).GetProperty("external").GetBoolean().ShouldBeFalse();
        AdditionalPorts(specs["api"]).ShouldBe([8080]);
    }

    [Fact]
    public async Task OnlyHttps_IsTheIngress()
    {
        var specs = await SpecsAsync(Manifest(new() { ["https"] = Http(8443, "https") }));

        Ingress(specs["api"]).GetProperty("targetPort").GetInt32().ShouldBe(8443);
        AdditionalPorts(specs["api"]).ShouldBeEmpty();
        Env(specs["web"], "API_HTTPS").ShouldBe("http://api");
    }
}
