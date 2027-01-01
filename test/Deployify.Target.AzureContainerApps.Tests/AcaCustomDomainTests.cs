using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Deployify.Tests.Shared;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.Target.AzureContainerApps.Tests;

/// <summary>Custom domains: asked for by name, bound once the app runs and the domain's DNS records are there.</summary>
public sealed class AcaCustomDomainTests : IDisposable
{
    private const string Id = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/containerApps/web";
    private const string Fqdn = "web.happy-sea.eastus.azurecontainerapps.io";
    private const string ManagedCertificate = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/managedEnvironments/test-env/managedCertificates/mc-1";
    private const string OwnCertificate = "/subscriptions/s/resourceGroups/test-rg/providers/Microsoft.App/managedEnvironments/test-env/certificates/my-cert";

    private readonly AcaFixtures.TempDir _dir = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _dir.Dispose();

    /// <summary>A fake Azure with one app, its domains, and the DNS records it sees.</summary>
    private sealed class Azure : ILogger<AcaDeploymentTarget>
    {
        public FakeProcessRunner Runner { get; }

        public List<string> Warnings { get; } = [];

        public JsonArray Domains { get; set; } = [];

        public JsonObject Dns { get; set; } = Analysis(verified: false);

        public Azure()
        {
            Runner = new FakeProcessRunner()
                .When(["containerapp", "list"], new ProcessResult(0, "[]", ""))
                .When(s => s.Args is ["containerapp", "show", ..], _ => new ProcessResult(0, App().ToJsonString(), ""))
                .When(s => s.Args.Contains("--yaml"), _ => new ProcessResult(0, App().ToJsonString(), ""))
                .When(s => s.Args is ["containerapp", "env", "show", ..] && s.Args.Contains("--query"), _ => new ProcessResult(0, "20.1.2.3\n", ""))
                .When(s => s.Args[0] == "rest", _ => new ProcessResult(0, Dns.ToJsonString(), ""));
        }

        public JsonObject App(JsonObject? tags = null) => new()
        {
            ["name"] = "web", ["id"] = Id, ["tags"] = tags,
            ["properties"] = new JsonObject
            {
                ["latestRevisionName"] = "web--v2", ["latestReadyRevisionName"] = "web--v2", ["customDomainVerificationId"] = "VERIFY123",
                ["configuration"] = new JsonObject { ["ingress"] = new JsonObject { ["fqdn"] = Fqdn, ["customDomains"] = Domains.DeepClone() } }
            }
        };

        public IEnumerable<string> Hostname(string command)
            => Runner.Calls.Where(c => c.Args is ["containerapp", "hostname", var sub, ..] && sub == command).Select(c => string.Join(' ', c.Args));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private static JsonObject Analysis(bool verified, string[]? cnames = null, string[]? a = null, string? conflict = null) => new()
    {
        ["customDomainVerificationTest"] = verified ? "Passed" : "Failed",
        ["customDomainVerificationFailureInfo"] = verified ? new JsonObject() : new JsonObject { ["message"] = "No TXT record was found." },
        ["hasConflictOnManagedEnvironment"] = conflict is not null,
        ["conflictingContainerAppResourceId"] = conflict ?? "",
        ["cNameRecords"] = new JsonArray([.. (cnames ?? []).Select(c => (JsonNode)c)]),
        ["aRecords"] = new JsonArray([.. (a ?? []).Select(c => (JsonNode)c)])
    };

    private static JsonObject Bound(string name, string? certificate) => new()
    {
        ["name"] = name, ["bindingType"] = certificate is null ? "Disabled" : "SniEnabled", ["certificateId"] = certificate
    };

    private static EnvironmentConfig Config(string services, string extra = "")
    {
        var config = AcaFixtures.AcaConfig();
        config.TargetConfig["aca"] = JsonDocument.Parse($$"""
            { "subscriptionId": "s", "resourceGroup": "test-rg", "environmentName": "test-env" {{extra}}, "services": {{services}} }
            """).RootElement;
        return config;
    }

    private static EnvironmentConfig With(string domains, string extra = "") => Config($$"""{ "web": { "customDomains": {{domains}} } }""", extra);

    private static AcaDeploymentTarget Target(Azure azure) => new(Substitute.For<IPublisher>(), azure) { Runner = azure.Runner };

    private static AspireManifest Web(bool external = true) => AcaFixtures.SingleService("web", external: external);

    private async Task<Azure> CompleteAsync(Azure azure, EnvironmentConfig config)
    {
        await Target(azure).CompleteAsync(Web(), config, _dir.Path, Ct);
        return azure;
    }

    private async Task<string> ProblemAsync(EnvironmentConfig config, AspireManifest? manifest = null)
        => (await Should.ThrowAsync<InvalidOperationException>(() => Target(new Azure()).GenerateAsync(manifest ?? Web(), config, _dir.Path, Ct))).Message;

    // ── binding ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task WithACnameToTheApp_GetsTheFreeCertificate()
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true, [Fqdn + "."]) }, With("""["WWW.Example.com"]"""));

        azure.Hostname("add").ShouldHaveSingleItem().ShouldContain("--name web --resource-group test-rg --hostname www.example.com");
        azure.Hostname("bind").ShouldHaveSingleItem().ShouldContain("--hostname www.example.com --environment test-env --validation-method CNAME");
        azure.Warnings.ShouldBeEmpty();
        var rest = azure.Runner.Calls.Single(c => c.Args[0] == "rest").Args;
        rest.ShouldContain(Id + "/listCustomHostNameAnalysis");
        rest.ShouldContain("customHostname=www.example.com");
        rest.ShouldNotContain(a => a.Contains('&'), "az is a batch file on Windows");
    }

    [Fact]
    public async Task WithAnARecordToTheEnvironment_IsCheckedOverHttp()
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true, a: ["20.1.2.3"]) }, With("""["example.com"]"""));

        azure.Hostname("bind").ShouldHaveSingleItem().ShouldContain("--validation-method HTTP");
    }

    [Fact]
    public async Task WithoutDnsRecords_SaysWhichToCreate_AndChangesNothing()
    {
        var azure = await CompleteAsync(new Azure(), With("""["www.example.com"]"""));

        var warning = azure.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain($"CNAME  www.example.com  {Fqdn}");
        warning.ShouldContain("TXT    asuid.www.example.com  VERIFY123");
        warning.ShouldContain("run apply again");
        warning.ShouldContain("No TXT record was found.");
        azure.Hostname("add").ShouldBeEmpty();
        azure.Hostname("bind").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("example.com", "  A      example.com  20.1.2.3")]
    [InlineData("example.co.uk", "an A record to 20.1.2.3 instead of the CNAME")]
    public async Task TheRootOfADomain_NeedsAnARecord(string domain, string expected)
        => (await CompleteAsync(new Azure(), With($"""["{domain}"]"""))).Warnings.ShouldHaveSingleItem().ShouldContain(expected);

    [Theory]
    [InlineData("example.cdn.cloudflare.net", null)]
    [InlineData(null, "104.16.0.1")]
    public async Task BehindAProxy_TheFreeCertificateIsntAskedFor(string? cname, string? a)
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true, cname is null ? [] : [cname], a is null ? [] : [a]) }, With("""["www.example.com"]"""));

        azure.Warnings.ShouldHaveSingleItem().ShouldContain($"record{(cname is null ? " to 104" : "")}");
        azure.Warnings[0].ShouldContain("not through a proxy");
        azure.Warnings[0].ShouldContain((cname ?? a)!);
        azure.Hostname("bind").ShouldBeEmpty();
    }

    [Fact]
    public async Task ASetValidation_SkipsTheLookAtTheRecord()
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true) }, With("""[{ "name": "www.example.com", "validation": "http" }]"""));

        azure.Hostname("bind").ShouldHaveSingleItem().ShouldContain("--validation-method HTTP");
    }

    [Fact]
    public async Task ACertificateOfYourOwn_IsBoundInOneStep_AlsoBehindAProxy()
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true, ["proxy.example.net"]) },
            With("""[{ "name": "*.example.com", "certificate": "my-cert" }]"""));

        azure.Hostname("add").ShouldBeEmpty("it would be without a certificate for a moment");
        var bind = azure.Hostname("bind").ShouldHaveSingleItem();
        bind.ShouldContain("--hostname *.example.com --environment test-env --certificate my-cert");
        bind.ShouldNotContain("--validation-method");
    }

    [Theory]
    [InlineData("\"www.example.com\"", ManagedCertificate)]
    [InlineData("\"www.example.com\"", OwnCertificate)]
    [InlineData("""{ "name": "www.example.com", "certificate": "my-cert" }""", OwnCertificate)]
    [InlineData($$"""{ "name": "www.example.com", "certificate": "{{OwnCertificate}}" }""", OwnCertificate)]
    public async Task ABoundDomain_IsLeftAlone(string domain, string certificate)
    {
        var azure = await CompleteAsync(new Azure { Domains = [Bound("www.example.com", certificate)] }, With($"[{domain}]"));

        azure.Runner.Calls.ShouldNotContain(c => c.Args[0] == "rest" || c.Args.Contains("hostname"));
        azure.Warnings.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnotherCertificate_ReplacesTheBoundOne()
        => (await CompleteAsync(new Azure { Domains = [Bound("www.example.com", OwnCertificate)], Dns = Analysis(true) },
                With("""[{ "name": "www.example.com", "certificate": "my-cert-2027" }]""")))
            .Hostname("bind").ShouldHaveSingleItem().ShouldContain("--certificate my-cert-2027");

    [Fact]
    public async Task ADomainWhoseCertificateFailedBefore_IsntAddedAgain()
    {
        var azure = await CompleteAsync(new Azure { Domains = [Bound("www.example.com", null)], Dns = Analysis(true, [Fqdn]) }, With("""["www.example.com"]"""));

        azure.Hostname("add").ShouldBeEmpty();
        azure.Hostname("bind").ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ADomainOfAnotherApp_IsntTaken()
    {
        var azure = await CompleteAsync(new Azure { Dns = Analysis(true, [Fqdn], conflict: Id.Replace("/web", "/shop")) }, With("""["www.example.com"]"""));

        azure.Warnings.ShouldHaveSingleItem().ShouldContain("shop has it");
        azure.Hostname("bind").ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedCertificate_IsAWarning_AndTheOtherDomainsGoOn()
    {
        var azure = new Azure { Dns = Analysis(true, [Fqdn]) };
        azure.Runner.When(s => s.Args.Contains("bind") && s.Args.Contains("a.example.com"), _ => new ProcessResult(1, "", "ERROR: issuance failed"));
        await CompleteAsync(azure, With("""["a.example.com", "b.example.com"]"""));

        var warning = azure.Warnings.ShouldHaveSingleItem();
        warning.ShouldContain("a.example.com");
        warning.ShouldContain("issuance failed");
        warning.ShouldContain("digicert.com");
        azure.Hostname("bind").Count().ShouldBe(2);
    }

    [Fact]
    public async Task APlainApply_BindsToo()
    {
        var azure = new Azure { Dns = Analysis(true, [Fqdn]) };
        var target = Target(azure);
        var config = With("""["www.example.com"]""");
        await target.GenerateAsync(Web(), config, _dir.Path, Ct);

        (await target.ApplyAsync(Web(), config, _dir.Path, Ct)).ShouldHaveSingleItem().Success.ShouldBeTrue();

        azure.Hostname("bind").ShouldHaveSingleItem();
        var calls = azure.Runner.Calls.ToList();
        calls.FindIndex(c => c.Args.Contains("bind")).ShouldBeGreaterThan(calls.FindIndex(c => c.Args.Contains("--yaml")));
    }

    // ── where they come from ─────────────────────────────────────────────────

    [Fact]
    public async Task TheEnvironmentsDomains_ReplaceTheAppHosts_AndAnEmptyListTakesThemAway()
    {
        var appHost = new AcaServiceSettings().AddCustomDomain("www.example.com").AddCustomDomain("shop.example.com", "my-cert");
        var manifest = Web();
        manifest.Resources["web"].Annotations = new() { [TargetSettings.Annotation(AcaServiceSettings.ManifestKey)] = appHost.ToManifest().ToJsonString() };

        (await DomainsAsync(Config("{}"))).ShouldBe("www.example.com, shop.example.com");
        (await DomainsAsync(With("""["staging.example.com"]"""))).ShouldBe("staging.example.com");
        (await DomainsAsync(With("[]"))).ShouldBe("no");
        (await DomainsAsync(Config("""{ "web": { "cpu": 1 } }"""))).ShouldBe("www.example.com, shop.example.com");
        (await DomainsAsync(Config("{}", """, "ingressType": "None" """))).ShouldBe("no");

        async Task<string> DomainsAsync(EnvironmentConfig config)
            => (await Target(new Azure()).ExplainAsync(manifest, config, Ct)).ShouldHaveSingleItem().AdditionalInfo["customDomains"];
    }

    [Fact]
    public async Task ADomainFromAParameter_IsEachEnvironmentsOwn()
    {
        var manifest = Web();
        manifest.Resources["domain"] = JsonSerializer.Deserialize<AspireResource>(
            """{ "type": "parameter.v0", "value": "{domain.inputs.value}", "inputs": { "value": { "type": "string" } } }""")!;
        var config = With("""["{domain.value}"]""");
        config.Parameters["domain"] = "www.example.com";

        (await Target(new Azure()).ExplainAsync(manifest, config, Ct)).ShouldHaveSingleItem().AdditionalInfo["customDomains"].ShouldBe("www.example.com");
    }

    [Fact]
    public async Task TheSpec_DoesntHaveThem_SoAnUpdateKeepsWhatIsBound()
    {
        await Target(new Azure()).GenerateAsync(Web(), With("""["www.example.com"]"""), _dir.Path, Ct);

        (await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(_dir.Path, "web.containerapp.json"), Ct)).ShouldNotContain("example.com");
    }

    // ── refusals ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""["https://www.example.com"]""", "isn't a domain name")]
    [InlineData("""["{nothing.value}"]""", "has no value")]
    [InlineData("""[{ "name": "www.example.com", "certificate": "{nothing.value}" }]""", "has no value")]
    [InlineData("""["localhost"]""", "isn't a domain name")]
    [InlineData("""["10.0.0.1"]""", "isn't a domain name")]
    [InlineData("""["*.example.com"]""", "wildcard")]
    [InlineData("""[{ "name": "www.example.com", "validation": "TXT" }]""", "CNAME or HTTP")]
    public async Task ADomainThatCantWork_StopsGenerate(string domains, string expected)
        => (await ProblemAsync(With(domains))).ShouldContain(expected);

    [Fact]
    public async Task AFreeCertificate_NeedsAPublicService()
    {
        (await ProblemAsync(With("""["www.example.com"]"""), Web(external: false))).ShouldContain("WithExternalHttpEndpoints");
        await Target(new Azure()).GenerateAsync(Web(external: false), With("""[{ "name": "www.example.com", "certificate": "c" }]"""), _dir.Path, Ct);
    }

    [Fact]
    public async Task AServiceWithoutAnEndpoint_CantHaveADomain()
    {
        var manifest = Web();
        manifest.Resources["web"].Bindings = null;

        (await ProblemAsync(With("""["www.example.com"]"""), manifest)).ShouldContain("no HTTP endpoint");
    }

    [Fact]
    public async Task OneDomainOnTwoServices_IsRefused()
    {
        var manifest = Web();
        manifest.Resources["shop"] = AcaFixtures.SingleService("shop", external: true).Resources["shop"];

        (await ProblemAsync(Config("""{ "web": { "customDomains": ["www.example.com"] }, "shop": { "customDomains": ["www.example.com"] } }"""), manifest))
            .ShouldContain("web and shop");
    }

    [Fact]
    public async Task DomainsInIngressToo_AreRefused()
        => (await ProblemAsync(Config("""
            { "web": { "customDomains": ["www.example.com"],
                       "resource": { "properties": { "configuration": { "ingress": { "customDomains": [{ "name": "x.example.com" }] } } } } } }
            """))).ShouldContain("Use the first");

    // ── diff ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Diff_ShowsADomainThatIsntBoundYet()
    {
        var config = With("""["www.example.com"]""");
        var azure = new Azure();
        var target = Target(azure);
        await target.GenerateAsync(Web(), config, _dir.Path, Ct);
        var spec = AcaFingerprint.Spec(await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(_dir.Path, "web.containerapp.json"), Ct));
        azure.Runner.When(["containerapp", "list"], new ProcessResult(0, "", "")).When(s => s.Args is ["containerapp", "list", ..], _ =>
        {
            var live = AcaFingerprint.Live(JsonDocument.Parse(azure.App().ToJsonString()).RootElement);
            return new ProcessResult(0, new JsonArray(azure.App(new JsonObject { [AcaFingerprint.SpecTag] = spec, [AcaFingerprint.LiveTag] = live })).ToJsonString(), "");
        });

        var entry = (await target.DiffAsync(Web(), config, _dir.Path, Ct)).ShouldHaveSingleItem();
        (entry.Kind, entry.Field, entry.NewValue).ShouldBe((DiffKind.Changed, "customDomains", "www.example.com"));

        azure.Domains = [Bound("www.example.com", ManagedCertificate)];
        (await target.DiffAsync(Web(), config, _dir.Path, Ct)).ShouldHaveSingleItem().Kind.ShouldBe(DiffKind.Unchanged);
    }
}
