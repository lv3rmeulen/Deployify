using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Deployify.Target.Nomad.Api;

namespace Deployify.Target.Nomad;

/// <summary>
/// Lets services find each other on a multi-node Nomad cluster.
/// </summary>
/// <remarks>
/// <para>
/// A reference to another service, such as <c>{api.bindings.http.url}</c>, can't be filled in
/// when the job is generated, because nobody knows yet which node the scheduler will place
/// <c>api</c> on, nor which host port Nomad will give it. The generator writes a
/// <see cref="Token"/> where the host goes and a <see cref="PortToken"/> where the port goes, and
/// the job's <c>template</c> block replaces them at runtime from the service catalog
/// (<c>nomadService</c>, or <c>service</c> when the provider is Consul). Both come from the same
/// registration: its address, and the host port of the binding from its
/// <c>deployify-port-&lt;label&gt;=&lt;port&gt;</c> tag (see <see cref="PortTags"/>).
/// </para>
/// <para>
/// The template uses <c>change_mode = "restart"</c>, so when a dependency moves the task
/// restarts with its new address.
/// </para>
/// </remarks>
public static partial class ServiceDiscovery
{
    private const string Prefix = "@@deployify-svc:";
    private const string PortPrefix = "@@deployify-port:";
    private const string Suffix = "@@";

    /// <summary>Prefix of the service tags that carry a binding's host port.</summary>
    public const string PortTagPrefix = "deployify-port-";

    /// <summary>Destination of the task's env template, inside the task's private secrets dir.</summary>
    public const string TemplateDestination = "secrets/deployify.env";

    /// <summary>Stands in for the host of <paramref name="service"/> until the template runs.</summary>
    public static string Token(string service) => $"{Prefix}{service}{Suffix}";

    /// <summary>
    /// Stands in for the host port of <paramref name="service"/>'s binding <paramref name="label"/>
    /// (a Nomad port label) until the template runs. <paramref name="containerPort"/> is used where no
    /// template can run.
    /// </summary>
    public static string PortToken(string service, string label, int containerPort)
        => $"{PortPrefix}{service}:{label}:{containerPort.ToString(CultureInfo.InvariantCulture)}{Suffix}";

    /// <summary>The tags a service registers its ports under, one per port label: <c>deployify-port-http=${NOMAD_HOST_PORT_http}</c>.</summary>
    public static List<string> PortTags(IEnumerable<string> labels)
        => [.. labels.Select(l => $"{PortTagPrefix}{l}=${{NOMAD_HOST_PORT_{l}}}")];

    /// <summary>True when <paramref name="value"/> refers to another service's address.</summary>
    public static bool HasReference(string? value)
        => value is not null && (value.Contains(Prefix, StringComparison.Ordinal) || value.Contains(PortPrefix, StringComparison.Ordinal));

    /// <summary>The services <paramref name="value"/> refers to, in order of first appearance.</summary>
    public static IEnumerable<string> References(string value)
        => AnyTokenRegex().Matches(value).Select(m => m.Groups["svc"].Value).Distinct(StringComparer.Ordinal);

    /// <summary>
    /// Replaces every host token with <paramref name="host"/> and every port token with its container
    /// port (used where no template can run).
    /// </summary>
    public static string Replace(string value, Func<string, string> host)
        => AnyTokenRegex().Replace(value, m => m.Groups["port"].Success ? m.Groups["port"].Value : host(m.Groups["svc"].Value));

    /// <summary>A readable form of <paramref name="value"/> for plan and explain output.</summary>
    public static string ForDisplay(string value)
        => AnyTokenRegex().Replace(value, m => m.Groups["label"].Success
            ? $"<{m.Groups["svc"].Value} {m.Groups["label"].Value} port via service discovery>"
            : $"<{m.Groups["svc"].Value} via service discovery>");

    /// <summary>
    /// Builds the template text that writes the task's env file: discovered variables, then
    /// secrets from Nomad Variables (one revision of them, see <see cref="NomadSecretRevisions"/>),
    /// whose values may also contain tokens.
    /// </summary>
    public static string TemplateData(
        string jobName,
        IReadOnlyDictionary<string, string> discoveredEnv,
        IReadOnlyDictionary<string, string> secretEnv,
        string provider)
    {
        var values = discoveredEnv.Values.Concat(secretEnv.Values).ToList();
        var services = values.SelectMany(References).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var vars = services.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => $"$svc{x.i}", StringComparer.Ordinal);
        var labels = services.ToDictionary(
            s => s,
            s => values.SelectMany(v => AnyTokenRegex().Matches(v))
                .Where(m => m.Groups["label"].Success && m.Groups["svc"].Value == s)
                .Select(m => m.Groups["label"].Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList(),
            StringComparer.Ordinal);

        var sb = new StringBuilder();
        foreach (var service in services)
        {
            AppendLookup(sb, service, vars[service], labels[service], provider);
        }

        foreach (var (key, value) in discoveredEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            sb.Append(key).Append('=').Append(ToTemplateText(value, vars)).Append('\n');
        }

        if (secretEnv.Count > 0)
        {
            sb.Append("{{ with nomadVar \"").Append(NomadVariables.JobPath(jobName)).Append("\" -}}\n");
            foreach (var (key, value) in secretEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                // The variable holds the value with its tokens; swap them for the looked-up values.
                // index works for any key, including ones that aren't Go identifiers.
                sb.Append(key).Append("={{ index . \"").Append(NomadSecretRevisions.TemplateKey(key)).Append('"');
                foreach (var token in AnyTokenRegex().Matches(value).Select(m => m.Value).Distinct(StringComparer.Ordinal))
                {
                    sb.Append(" | replaceAll \"").Append(token).Append("\" ").Append(Variable(AnyTokenRegex().Match(token), vars));
                }

                sb.Append(" }}\n");
            }

            sb.Append("{{- end }}\n");
        }

        return sb.ToString();
    }

    /// <summary>The task's <c>template</c> that writes its env file and restarts it when an address changes.</summary>
    public static NomadTemplate Template(
        string jobName,
        IReadOnlyDictionary<string, string> discoveredEnv,
        IReadOnlyDictionary<string, string> secretEnv,
        string provider)
        => new()
        {
            EmbeddedTmpl = TemplateData(jobName, discoveredEnv, secretEnv, provider),
            DestPath = TemplateDestination,
            Envvars = true,
            ChangeMode = "restart"
        };

    /// <summary>
    /// Declares <paramref name="variable"/> (and one variable per port label) and sets them from one
    /// registered instance of <paramref name="service"/>: its address, and the host ports its tags
    /// carry. The trailing <c>-}}</c> keeps the line out of the env file.
    /// </summary>
    private static void AppendLookup(StringBuilder sb, string service, string variable, IReadOnlyList<string> labels, string provider)
    {
        sb.Append("{{ ").Append(variable).Append(" := \"\" }}");
        foreach (var label in labels)
        {
            sb.Append("{{ ").Append(variable).Append('_').Append(label).Append(" := \"\" }}");
        }

        if (string.Equals(provider, "consul", StringComparison.OrdinalIgnoreCase))
        {
            sb.Append("{{ range service \"").Append(service).Append("\" }}");
        }
        else
        {
            // Picks one instance per allocation by a stable hash, so callers spread over replicas.
            sb.Append("{{ range nomadService 1 (env \"NOMAD_ALLOC_ID\") \"").Append(service).Append("\" }}");
        }

        sb.Append("{{ ").Append(variable).Append(" = .Address }}");
        if (labels.Count > 0)
        {
            sb.Append("{{ range .Tags }}");
            foreach (var label in labels)
            {
                var tag = $"{PortTagPrefix}{label}=";
                sb.Append("{{ if . | regexMatch \"^").Append(tag).Append("\" }}{{ ")
                    .Append(variable).Append('_').Append(label)
                    .Append(" = . | replaceAll \"").Append(tag).Append("\" \"\" }}{{ end }}");
            }

            sb.Append("{{ end }}");
        }

        sb.Append("{{ end -}}\n");
    }

    /// <summary>Literal text with tokens swapped for template variables; any literal <c>{{</c> is escaped.</summary>
    private static string ToTemplateText(string value, IReadOnlyDictionary<string, string> vars)
    {
        var sb = new StringBuilder();
        var last = 0;
        foreach (Match m in AnyTokenRegex().Matches(value))
        {
            sb.Append(EscapeLiteral(value[last..m.Index]));
            sb.Append("{{ ").Append(Variable(m, vars)).Append(" }}");
            last = m.Index + m.Length;
        }

        sb.Append(EscapeLiteral(value[last..]));
        return sb.ToString();
    }

    /// <summary>The template variable a token stands for: the address, or the port of one label.</summary>
    private static string Variable(Match token, IReadOnlyDictionary<string, string> vars)
        => token.Groups["label"].Success
            ? $"{vars[token.Groups["svc"].Value]}_{token.Groups["label"].Value}"
            : vars[token.Groups["svc"].Value];

    private static string EscapeLiteral(string text) => text.Replace("{{", "{{ \"{{\" }}", StringComparison.Ordinal);

    /// <summary>A host token (<c>svc</c>) or a port token (<c>svc</c>, <c>label</c>, <c>port</c>).</summary>
    [GeneratedRegex("@@deployify-svc:(?<svc>.+?)@@|@@deployify-port:(?<svc>[^:@]+):(?<label>[A-Za-z0-9_]+):(?<port>[0-9]+)@@")]
    private static partial Regex AnyTokenRegex();
}
