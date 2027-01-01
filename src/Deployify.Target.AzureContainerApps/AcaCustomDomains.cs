using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// A domain of your own for a Container App. In JSON it is the name alone, <c>"www.example.com"</c>, or
/// <c>{ "name": "www.example.com", "certificate": "my-cert" }</c>.
/// </summary>
[JsonConverter(typeof(AcaCustomDomainConverter))]
public sealed partial class AcaCustomDomain
{
    /// <summary>The domain, e.g. "www.example.com".</summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// The name or resource ID of a certificate in the Container Apps environment. Null or empty: Azure's free managed
    /// certificate, which Deployify asks for and Azure renews.
    /// </summary>
    public string? Certificate { get; set; }

    /// <summary>
    /// How Azure checks the domain for the free certificate: <c>CNAME</c> or <c>HTTP</c> (for an A record). Null:
    /// Deployify chooses by the DNS record it finds. Setting it also skips that look at the record.
    /// </summary>
    public string? Validation { get; set; }

    [JsonIgnore]
    internal bool IsManaged => string.IsNullOrEmpty(Certificate);

    /// <summary>A name is compared in lowercase, which is how the Azure CLI writes it on the app.</summary>
    internal AcaCustomDomain Normalized() => new()
    {
        Name = Name.Trim().TrimEnd('.').ToLowerInvariant(),
        Certificate = string.IsNullOrWhiteSpace(Certificate) ? null : Certificate.Trim(),
        Validation = string.IsNullOrWhiteSpace(Validation) ? null : Validation.Trim().ToUpperInvariant()
    };

    /// <summary>What is wrong with the domain itself, or null.</summary>
    internal string? Problem()
    {
        if (new[] { Name, Certificate }.FirstOrDefault(t => t?.Contains('{') == true) is { } unresolved)
        {
            return $"'{unresolved}' has no value in this environment; give the parameter one, or set the service's customDomains to [] in aca.services for no domain";
        }

        if (Name.Length > 253 || !DomainName().IsMatch(Name))
        {
            return $"'{Name}' isn't a domain name; write it without https:// or a path, such as \"www.example.com\"";
        }

        if (IsManaged && Name.StartsWith("*.", StringComparison.Ordinal))
        {
            return $"'{Name}' is a wildcard, for which Azure has no free certificate; upload one to the Container Apps environment and " +
                   "set its name as the domain's certificate";
        }

        return Validation is null or "CNAME" or "HTTP"
            ? null
            : $"the validation of '{Name}' is '{Validation}'; it can be CNAME or HTTP";
    }

    [GeneratedRegex(@"^(\*\.)?([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9-]*[a-z][a-z0-9-]*$")]
    private static partial Regex DomainName();
}

/// <summary>Reads a domain from its name alone or from an object, and writes the shorter of the two.</summary>
internal sealed class AcaCustomDomainConverter : JsonConverter<AcaCustomDomain>
{
    public override AcaCustomDomain Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (JsonNode.Parse(ref reader))
        {
            case JsonValue name when name.GetValueKind() == JsonValueKind.String:
                return new AcaCustomDomain { Name = name.ToString() };
            case JsonObject o:
                string? Text(string property) => o.FirstOrDefault(p => string.Equals(p.Key, property, StringComparison.OrdinalIgnoreCase)).Value?.ToString();
                return new AcaCustomDomain { Name = Text("name") ?? "", Certificate = Text("certificate"), Validation = Text("validation") };
            default:
                throw new JsonException("A custom domain is its name, or an object with its name and certificate.");
        }
    }

    public override void Write(Utf8JsonWriter writer, AcaCustomDomain value, JsonSerializerOptions options)
    {
        if (value.Certificate is null && value.Validation is null)
        {
            writer.WriteStringValue(value.Name);
            return;
        }

        writer.WriteStartObject();
        writer.WriteString("name", value.Name);
        if (value.Certificate is not null)
        {
            writer.WriteString("certificate", value.Certificate);
        }

        if (value.Validation is not null)
        {
            writer.WriteString("validation", value.Validation);
        }

        writer.WriteEndObject();
    }
}

/// <summary>A domain an app has in Azure; <paramref name="CertificateId"/> is null while no certificate is bound to it.</summary>
public sealed record AcaBoundDomain(string Name, string? CertificateId)
{
    /// <summary>The <c>customDomains</c> of an app's ingress, from <c>az containerapp show</c> or <c>list</c>.</summary>
    internal static IReadOnlyList<AcaBoundDomain> Parse(JsonElement ingress)
        => ingress.ValueKind == JsonValueKind.Object && ingress.TryGetProperty("customDomains", out var domains) && domains.ValueKind == JsonValueKind.Array
            ? [.. domains.EnumerateArray().Select(d => new AcaBoundDomain(AcaJson.Str(d, "name") ?? "",
                AcaJson.Str(d, "certificateId") is { Length: > 0 } id && !string.Equals(AcaJson.Str(d, "bindingType"), "Disabled", StringComparison.OrdinalIgnoreCase)
                    ? id : null))]
            : [];

    /// <summary>
    /// Whether this is <paramref name="wanted"/> with its certificate. One that asks for the free certificate is content
    /// with any, so a certificate someone bound by hand is never replaced.
    /// </summary>
    internal bool Satisfies(AcaCustomDomain wanted)
        => string.Equals(Name, wanted.Name, StringComparison.OrdinalIgnoreCase) && CertificateId is { } id &&
           (wanted.IsManaged || string.Equals(id, wanted.Certificate, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id[(id.LastIndexOf('/') + 1)..], wanted.Certificate, StringComparison.OrdinalIgnoreCase));
}

/// <summary>What an app's custom domains need to know of it.</summary>
public sealed record AcaDomainHost(string Id, string? Fqdn, string? VerificationId, IReadOnlyList<AcaBoundDomain> Domains);

/// <summary>Azure's look at a domain's DNS records (<c>listCustomHostNameAnalysis</c>).</summary>
public sealed record AcaHostnameAnalysis(
    bool Verified, string? Failure, string? ConflictingAppId, IReadOnlyList<string> CNames, IReadOnlyList<string> ARecords)
{
    public static AcaHostnameAnalysis Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        bool True(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        IReadOnlyList<string> List(string name)
            => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? [.. v.EnumerateArray().Select(r => r.GetString()?.Trim().TrimEnd('.')).OfType<string>()]
                : [];

        var conflict = True("hasConflictOnManagedEnvironment") || True("conflictWithEnvironmentCustomDomain");
        return new AcaHostnameAnalysis(
            string.Equals(AcaJson.Str(root, "customDomainVerificationTest"), "Passed", StringComparison.OrdinalIgnoreCase) ||
            True("isHostnameAlreadyVerified"),
            root.TryGetProperty("customDomainVerificationFailureInfo", out var info) && info.ValueKind == JsonValueKind.Object
                ? AcaJson.Str(info, "message") : null,
            conflict ? AcaJson.Str(root, "conflictingContainerAppResourceId") is { Length: > 0 } id ? id : "the Container Apps environment" : null,
            List("cNameRecords"), List("aRecords"));
    }
}

public sealed partial class AcaDeploymentTarget
{
    /// <summary>
    /// Gives the apps the custom domains they ask for and don't have yet, once they run: Azure only takes a domain whose
    /// DNS records are there, and calls the app to issue a certificate. The records name things that exist once the app
    /// does, so on a first deploy they can't be there; then a warning lists them, and a later apply goes on. Nothing
    /// here fails a deploy, since the app works without its domain. Domains it no longer asks for stay.
    /// </summary>
    private async Task BindCustomDomainsAsync(IEnumerable<AcaApp> apps, AcaTargetConfig cfg, AcaCliClient client, CancellationToken ct)
    {
        string? environmentIp = null;
        foreach (var app in apps.Where(a => a.CustomDomains.Count > 0))
        {
            AcaDomainHost? host;
            try
            {
                host = await client.GetDomainHostAsync(app.Name, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Could not check the custom domains of {Name} ({Message}); the next apply tries again.", app.Name, ex.Message);
                continue;
            }

            foreach (var domain in app.CustomDomains.Where(d => host is not null && !host.Domains.Any(live => live.Satisfies(d))))
            {
                try
                {
                    await BindAsync(app, domain, host!);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(
                        "The custom domain {Domain} of {Name} has no certificate yet: {Message}{Hint} The app itself is deployed. Run apply again to retry.",
                        domain.Name, app.Name, ex.Message.TrimEnd('.') + ".",
                        domain.IsManaged ? " If the domain has CAA records, one must allow digicert.com, which issues the free certificate." : "");
                }
            }
        }

        async Task BindAsync(AcaApp app, AcaCustomDomain domain, AcaDomainHost host)
        {
            var dns = await client.AnalyzeHostnameAsync(host.Id, domain.Name, ct);
            if (dns.ConflictingAppId is { } other && !string.Equals(other, host.Id, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("{Name} doesn't get the custom domain {Domain}: {Other} has it, in the same Container Apps environment.",
                    app.Name, domain.Name, other[(other.LastIndexOf('/') + 1)..]);
                return;
            }

            var validation = domain.Validation;
            if (domain.IsManaged && validation is null && dns.Verified)
            {
                // The free certificate needs a record that leads straight to the app: one through a proxy doesn't do.
                validation = dns.CNames.Contains(host.Fqdn, StringComparer.OrdinalIgnoreCase) ? "CNAME"
                    : dns.CNames.Count == 0 && dns.ARecords.Count > 0 && dns.ARecords.Contains(await IpAsync()) ? "HTTP"
                    : null;
            }

            if (!dns.Verified || (domain.IsManaged && validation is null))
            {
                logger.LogWarning("{Instructions}", DnsInstructions(app.Name, domain, host, dns, await IpAsync()));
                return;
            }

            if (domain.IsManaged)
            {
                if (!host.Domains.Any(d => string.Equals(d.Name, domain.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    // Azure only issues a certificate for a domain that is on an app. Until then it has none.
                    await client.AddHostnameAsync(app.Name, domain.Name, ct);
                }

                logger.LogInformation("Waiting for Azure to issue the certificate of {Domain}; this takes a few minutes, and can take 20.", domain.Name);
            }

            await client.BindHostnameAsync(app.Name, domain.Name, domain.Certificate, validation, ct);
            logger.LogInformation("{Name} is at https://{Domain}", app.Name, domain.Name);
        }

        async Task<string> IpAsync() => environmentIp ??= await client.GetEnvironmentIpAsync(ct);
    }

    /// <summary>The DNS records a domain needs, and what it has instead.</summary>
    internal static string DnsInstructions(string service, AcaCustomDomain domain, AcaDomainHost host, AcaHostnameAnalysis dns, string environmentIp)
    {
        var bare = domain.Name.StartsWith("*.", StringComparison.Ordinal) ? domain.Name[2..] : domain.Name;
        var labels = domain.Name.Split('.');
        var apex = labels.Length == 2;
        var now = dns.CNames.Count > 0 ? "a CNAME to " + string.Join(", ", dns.CNames)
            : dns.ARecords.Count > 0 ? "an A record to " + string.Join(", ", dns.ARecords)
            : null;
        var lines = new List<string>
        {
            $"The custom domain {domain.Name} of {service} waits for its DNS records. Create them where you manage the domain, then run apply again:",
            apex ? $"  A      {domain.Name}  {environmentIp}" : $"  CNAME  {domain.Name}  {host.Fqdn}",
            $"  TXT    asuid.{bare}  {host.VerificationId}"
        };
        if (labels.Length == 3 && labels[1].Length <= 3)
        {
            // example.co.uk: a domain's root can't have a CNAME, and its name alone doesn't tell.
            lines.Add($"  (If {domain.Name} is the root of your domain: an A record to {environmentIp} instead of the CNAME.)");
        }

        if (now is not null)
        {
            lines.Add($"It has {now} now." + (domain.IsManaged
                ? " The free certificate needs a record that leads straight to the app, not through a proxy such as Cloudflare's."
                : ""));
        }

        if (!dns.Verified && dns.Failure is { Length: > 0 } failure)
        {
            lines.Add($"Azure says: {failure.Trim()}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
