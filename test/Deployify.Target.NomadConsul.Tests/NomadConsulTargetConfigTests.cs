using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Shouldly;
using Xunit;

namespace Deployify.Target.NomadConsul.Tests;

/// <summary>The nomad and consul blocks of the settings, and the flat keys of earlier versions.</summary>
public sealed class NomadConsulTargetConfigTests
{
    private static NomadConsulTargetConfig Read(string json)
        => JsonSerializer.Deserialize<NomadConsulTargetConfig>(json, TargetConfigJsonOptions.Default)!;

    [Fact]
    public void TheBlocks_UseTheNomadTargetsNames()
    {
        var cfg = Read("""
            {"nomad":{"address":"https://nomad:4646","token":"env:NT","namespace":"apps","region":"eu","caCert":"ca.pem","tlsServerName":"server.eu.nomad"},
             "consul":{"address":"https://consul:8501","token":"env:CT","datacenter":"dc2","namespace":"team","tlsSkipVerify":true}}
            """);

        cfg.NomadAddress.ShouldBe("https://nomad:4646");
        cfg.NomadToken.ShouldBe("env:NT");
        cfg.NomadNamespace.ShouldBe("apps");
        cfg.NomadRegion.ShouldBe("eu");
        cfg.NomadCaCert.ShouldBe("ca.pem");
        cfg.NomadTlsServerName.ShouldBe("server.eu.nomad");
        cfg.ConsulAddress.ShouldBe("https://consul:8501");
        cfg.ConsulToken.ShouldBe("env:CT");
        cfg.ConsulDatacenter.ShouldBe("dc2");
        cfg.ConsulNamespace.ShouldBe("team");
        cfg.ConsulTlsSkipVerify.ShouldBe(true);
        cfg.LegacyKeys.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("nomadAddress", "consulDatacenter")]
    [InlineData("NomadAddress", "ConsulDatacenter")]
    public void TheFlatKeysOfEarlierVersions_AreStillRead_AndNamedForTheWarning(string address, string datacenter)
    {
        var cfg = Read($$"""{"{{address}}":"http://old:4646","nomadNamespace":"mesh","nomadTlsSkipVerify":true,"{{datacenter}}":"dc9"}""");

        cfg.NomadAddress.ShouldBe("http://old:4646");
        cfg.NomadNamespace.ShouldBe("mesh");
        cfg.NomadTlsSkipVerify.ShouldBe(true);
        cfg.ConsulDatacenter.ShouldBe("dc9");
        cfg.LegacyKeys.Select(k => k.Key).Order().ShouldBe(["consulDatacenter", "nomadAddress", "nomadNamespace", "nomadTlsSkipVerify"]);
        cfg.LegacyKeys.ShouldContain(("nomadAddress", "nomad.address"));
    }

    [Fact]
    public void ABlocksOwnSetting_WinsOverItsFlatKey_WhicheverComesFirst()
    {
        Read("""{"nomadAddress":"http://old:4646","nomad":{"address":"http://new:4646"}}""").NomadAddress.ShouldBe("http://new:4646");
        Read("""{"nomad":{"address":"http://new:4646"},"nomadAddress":"http://old:4646"}""").NomadAddress.ShouldBe("http://new:4646");
        // A flat key fills what the block leaves out.
        Read("""{"nomad":{"address":"http://new:4646"},"nomadToken":"env:T"}""").NomadToken.ShouldBe("env:T");
    }

    [Fact]
    public void WrittenAgain_ASettingsFileHasTheBlocks_AndNoFlatKeys()
    {
        var cfg = Read("""{"nomadAddress":"http://old:4646","consulToken":"env:CT","nomadNamespace":"mesh"}""");

        var json = JsonSerializer.Serialize(cfg, TargetConfigJsonOptions.Default);
        using var doc = JsonDocument.Parse(json);

        doc.RootElement.GetProperty("Nomad").GetProperty("Address").GetString().ShouldBe("http://old:4646");
        doc.RootElement.GetProperty("Nomad").GetProperty("Namespace").GetString().ShouldBe("mesh");
        doc.RootElement.GetProperty("Consul").GetProperty("Token").GetString().ShouldBe("env:CT");
        json.ShouldNotContain("NomadAddress");
        json.ShouldNotContain("ConsulToken");
        json.ShouldNotContain("NomadNamespace");
    }

    [Fact]
    public void TheNamespace_IsDefault_WhenNeitherFormSetsIt()
        => Read("{}").NomadNamespace.ShouldBe("default");

    /// <summary>
    /// A setting that applies to both Nomad targets belongs in <see cref="NomadTargetConfigBase"/>, so
    /// neither can miss it. When this fails for a new setting, move it there, or add it to the list if
    /// it only makes sense on this target.
    /// </summary>
    [Fact]
    public void OnlyWhatDiffersBetweenTheNomadTargets_IsOutsideTheSharedSettings()
    {
        OwnSettings(typeof(NomadTargetConfig)).ShouldBe(
        [
            "Address", "ArtifactStore", "CaCert", "CaPath", "ClientCert", "ClientKey", "DeploymentMode", "FixedPorts",
            "InternalHostNetwork", "Namespace", "Region", "ServiceProvider", "TlsServerName", "TlsSkipVerify", "Token"
        ]);
        OwnSettings(typeof(NomadConsulTargetConfig)).ShouldBe(
            ["Consul", "EnableIngressGateway", "IngressGatewayName", "Nomad", "UpstreamBasePort"]);

        // The connection settings are flat on Nomad and in the nomad block here, under the same names.
        OwnSettings(typeof(NomadConnection)).ShouldBeSubsetOf(OwnSettings(typeof(NomadTargetConfig)));

        static string[] OwnSettings(Type type) =>
        [
            .. type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
                .Select(p => p.Name)
                .Order(StringComparer.Ordinal)
        ];
    }
}
