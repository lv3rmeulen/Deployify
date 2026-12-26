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
/// <c>deployify-port-&lt;label&gt;=&lt;port&gt;</c> tag (see <see cref="PortTags"/>). A service with ports on
/// more than one host network has an address for each port, in its
/// <c>deployify-addr-&lt;label&gt;=&lt;address&gt;</c> tags (see <see cref="AddressTags"/>).
/// </para>
/// <para>
/// The template uses <c>change_mode = "restart"</c>, so when a dependency moves the task
/// restarts with its new address. While no instance of a dependency is registered at all, such as
/// between its old and its new one, nothing is rendered: a running task keeps the address it has, and a
/// new one starts once there is one (see <see cref="AppendLookup"/>).
/// </para>
/// </remarks>
public static partial class ServiceDiscovery
{
    private const string Prefix = "@@deployify-svc:";
    private const string PortPrefix = "@@deployify-port:";
    private const string AddressPrefix = "@@deployify-addr:";
    private const string Suffix = "@@";

    /// <summary>Prefix of the service tags that carry a binding's host port.</summary>
    public const string PortTagPrefix = "deployify-port-";

    /// <summary>Prefix of the service tags that carry the address a binding's host port listens on.</summary>
    public const string AddressTagPrefix = "deployify-addr-";

    /// <summary>Destination of the task's env template, inside the task's private secrets dir.</summary>
    public const string TemplateDestination = "secrets/deployify.env";

    /// <summary>Stands in for the host of <paramref name="service"/> until the template runs.</summary>
    public static string Token(string service) => $"{Prefix}{service}{Suffix}";

    /// <summary>
    /// Stands in for the host of <paramref name="service"/>'s binding <paramref name="label"/> (a Nomad
    /// port label) until the template runs, for a service whose ports have different addresses.
    /// </summary>
    public static string Token(string service, string label) => $"{AddressPrefix}{service}:{label}{Suffix}";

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

    /// <summary>
    /// The tags a service with ports on more than one host network registers their addresses under,
    /// one per port label: <c>deployify-addr-http=${NOMAD_HOST_IP_http}</c>.
    /// </summary>
    public static List<string> AddressTags(IEnumerable<string> labels)
        => [.. labels.Select(l => $"{AddressTagPrefix}{l}=${{NOMAD_HOST_IP_{l}}}")];

    /// <summary>True when <paramref name="value"/> refers to another service's address.</summary>
    public static bool HasReference(string? value)
        => value is not null && AnyTokenRegex().IsMatch(value);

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
    /// whose values may also contain tokens. <paramref name="task"/> is the task the template is for, and
    /// its group; <paramref name="stopped"/> are the services that run no instance on purpose, which
    /// aren't waited for.
    /// </summary>
    public static string TemplateData(
        string jobName,
        string task,
        IReadOnlyDictionary<string, string> discoveredEnv,
        IReadOnlyDictionary<string, string> secretEnv,
        string provider,
        IReadOnlySet<string>? stopped = null)
    {
        var values = discoveredEnv.Values.Concat(secretEnv.Values).ToList();
        var services = values.SelectMany(References).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var vars = services.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => $"$svc{x.i}", StringComparer.Ordinal);
        List<string> Labels(string service, string group)
            => [.. values.SelectMany(v => AnyTokenRegex().Matches(v))
                .Where(m => m.Groups[group].Success && m.Groups["svc"].Value == service)
                .Select(m => m.Groups[group].Value)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)];

        var sb = new StringBuilder();
        foreach (var service in services)
        {
            AppendLookup(sb, service, vars[service], Labels(service, "label"), Labels(service, "addr"), provider,
                waitPath: stopped?.Contains(service) == true ? null : $"{NomadVariables.JobPath(jobName)}/{task}/{task}");
        }

        foreach (var (key, value) in discoveredEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            CheckKey(jobName, key);
            sb.Append(key).Append("={{ print").Append(ToPrintOperands(value, vars)).Append(" | toJSON }}\n");
        }

        if (secretEnv.Count > 0)
        {
            sb.Append("{{ with nomadVar \"").Append(NomadVariables.JobPath(jobName)).Append("\" -}}\n");
            foreach (var (key, value) in secretEnv.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                CheckKey(jobName, key);
                // The variable holds the value with its tokens; swap them for the looked-up values.
                // index works for any key, including ones that aren't Go identifiers; it gives an item,
                // whose .Value is the text (replaceAll takes only a string).
                // toJSON writes the result as a quoted string that Nomad's env file reader takes as it
                // is: unquoted, a # would start a comment and a newline or quote would break the file.
                sb.Append(key).Append("={{ (index . \"").Append(NomadSecretRevisions.TemplateKey(key)).Append("\").Value");
                foreach (var token in AnyTokenRegex().Matches(value).Select(m => m.Value).Distinct(StringComparer.Ordinal))
                {
                    sb.Append(" | replaceAll \"").Append(token).Append("\" ").Append(Variable(AnyTokenRegex().Match(token), vars));
                }

                sb.Append(" | toJSON }}\n");
            }

            sb.Append("{{- end }}\n");
        }

        return sb.ToString();
    }

    /// <summary>The task's <c>template</c> that writes its env file and restarts it when an address changes.</summary>
    public static NomadTemplate Template(
        string jobName,
        string task,
        IReadOnlyDictionary<string, string> discoveredEnv,
        IReadOnlyDictionary<string, string> secretEnv,
        string provider,
        IReadOnlySet<string>? stopped = null)
        => new()
        {
            EmbeddedTmpl = TemplateData(jobName, task, discoveredEnv, secretEnv, provider, stopped),
            DestPath = TemplateDestination,
            Envvars = true,
            ChangeMode = "restart"
        };

    /// <summary>
    /// Declares <paramref name="variable"/> (and one variable per port label) and sets them from one
    /// registered instance of <paramref name="service"/>: its address, and the host ports and
    /// addresses its tags carry. A port without an address tag is at the instance's own address, as for
    /// one registered before it had such tags. The trailing <c>-}}</c> keeps the line out of the env file.
    /// </summary>
    /// <remarks>
    /// Without an instance, the template reads <paramref name="waitPath"/>, a variable that doesn't exist.
    /// Nomad doesn't render a template that misses a variable, so the file keeps its last addresses, and the
    /// task isn't restarted to run without them. It is a path the task may always read, and that Deployify
    /// never writes. Consul only lists healthy instances unless asked for all; an unhealthy one is still
    /// better than none, and two services that call each other would otherwise both wait forever.
    /// </remarks>
    private static void AppendLookup(
        StringBuilder sb, string service, string variable, IReadOnlyList<string> labels, IReadOnlyList<string> addressLabels, string provider, string? waitPath)
    {
        sb.Append("{{ ").Append(variable).Append(" := \"\" }}");
        foreach (var label in labels)
        {
            sb.Append("{{ ").Append(variable).Append('_').Append(label).Append(" := \"\" }}");
        }

        foreach (var label in addressLabels)
        {
            sb.Append("{{ ").Append(AddressVariable(variable, label)).Append(" := \"\" }}");
        }

        var none = $"{{{{ if eq {variable} \"\" }}}}";
        if (string.Equals(provider, "consul", StringComparison.OrdinalIgnoreCase))
        {
            // Consul lists them all. Each allocation takes the one whose ID, hashed with its own, comes last:
            // the stable choice nomadService makes, so that callers spread over replicas and only move when
            // their instance goes or a new one suits them better.
            var pick = variable.Replace("$svc", "$pick", StringComparison.Ordinal);
            sb.Append("{{ ").Append(pick).Append(" := \"\" }}");
            AppendInstance(sb, $"service \"{service}\"", variable, labels, addressLabels, pick);
            sb.Append(none);
            AppendInstance(sb, $"service \"{service}|any\"", variable, labels, addressLabels, pick);
            sb.Append("{{ end }}");
        }
        else
        {
            // Picks one instance per allocation by a stable hash, so callers spread over replicas.
            AppendInstance(sb, $"nomadService 1 (env \"NOMAD_ALLOC_ID\") \"{service}\"", variable, labels, addressLabels);
        }

        if (waitPath is not null)
        {
            sb.Append(none).Append("{{ with nomadVar \"").Append(waitPath).Append("\" }}{{ end }}{{ end }}");
        }

        // Every line ends in an end; its last one trims the line break.
        sb.Length -= "{{ end }}".Length;
        sb.Append("{{ end -}}\n");
    }

    /// <summary>
    /// Sets the variables of <see cref="AppendLookup"/> from the instance <paramref name="query"/> finds, if
    /// any. For a query that finds more than one, <paramref name="pick"/> is the variable that holds the
    /// highest hash so far.
    /// </summary>
    private static void AppendInstance(
        StringBuilder sb, string query, string variable, IReadOnlyList<string> labels, IReadOnlyList<string> addressLabels, string? pick = null)
    {
        sb.Append("{{ range ").Append(query).Append(" }}");
        if (pick is not null)
        {
            sb.Append("{{ $hash := print (env \"NOMAD_ALLOC_ID\") .ID | sha256Hex }}{{ if gt $hash ").Append(pick)
                .Append(" }}{{ ").Append(pick).Append(" = $hash }}");
            foreach (var label in labels)
            {
                // Not the port of an instance looked at before, should this one have no tag for it.
                sb.Append("{{ ").Append(variable).Append('_').Append(label).Append(" = \"\" }}");
            }
        }

        sb.Append("{{ ").Append(variable).Append(" = .Address }}");
        foreach (var label in addressLabels)
        {
            sb.Append("{{ ").Append(AddressVariable(variable, label)).Append(" = .Address }}");
        }

        var tags = labels.Select(l => (Tag: $"{PortTagPrefix}{l}=", Variable: $"{variable}_{l}"))
            .Concat(addressLabels.Select(l => (Tag: $"{AddressTagPrefix}{l}=", Variable: AddressVariable(variable, l))))
            .ToList();
        if (tags.Count > 0)
        {
            sb.Append("{{ range .Tags }}");
            foreach (var (tag, target) in tags)
            {
                sb.Append("{{ if . | regexMatch \"^").Append(tag).Append("\" }}{{ ")
                    .Append(target)
                    .Append(" = . | replaceAll \"").Append(tag).Append("\" \"\" }}{{ end }}");
            }

            sb.Append("{{ end }}");
        }

        sb.Append(pick is null ? "{{ end }}" : "{{ end }}{{ end }}");
    }

    /// <summary>
    /// The operands of a template <c>print</c> that builds <paramref name="value"/>: its literal text
    /// as Go strings, and a template variable for each token. <c>print</c> puts no spaces between
    /// strings, so they join up as they are.
    /// </summary>
    private static string ToPrintOperands(string value, IReadOnlyDictionary<string, string> vars)
    {
        var sb = new StringBuilder();
        var last = 0;
        foreach (Match m in AnyTokenRegex().Matches(value))
        {
            if (m.Index > last)
            {
                sb.Append(' ').Append(GoString(value[last..m.Index]));
            }

            sb.Append(' ').Append(Variable(m, vars));
            last = m.Index + m.Length;
        }

        if (last < value.Length || last == 0)
        {
            sb.Append(' ').Append(GoString(value[last..]));
        }

        return sb.ToString();
    }

    /// <summary>The template variable a token stands for: the address, or the port or address of one label.</summary>
    private static string Variable(Match token, IReadOnlyDictionary<string, string> vars)
    {
        var variable = vars[token.Groups["svc"].Value];
        return token.Groups["label"].Success ? $"{variable}_{token.Groups["label"].Value}"
            : token.Groups["addr"].Success ? AddressVariable(variable, token.Groups["addr"].Value)
            : variable;
    }

    /// <summary>The variable for one label's address: <c>$addr0_http</c> for <c>$svc0</c>, which no port's variable is called.</summary>
    private static string AddressVariable(string variable, string label)
        => $"{variable.Replace("$svc", "$addr", StringComparison.Ordinal)}_{label}";

    /// <summary><paramref name="text"/> as a Go string literal, for use inside a template action.</summary>
    internal static string GoString(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ' or '\x7f': sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture)); break;
                default: sb.Append(c); break;
            }
        }

        return sb.Append('"').ToString();
    }

    /// <summary>
    /// Nomad reads the env file with go-envparse, which refuses the whole file, and so fails the
    /// task, when a name doesn't start with a letter or <c>_</c> and go on with letters, digits,
    /// <c>_</c>, <c>.</c> and <c>/</c>. Such a variable can only be set in the job's <c>env</c>, which
    /// can't carry secrets or looked-up addresses.
    /// </summary>
    public static void CheckKey(string jobName, string key)
    {
        if (!EnvFileKeyRegex().IsMatch(key))
        {
            throw new InvalidOperationException(
                $"Service '{jobName}': the environment variable '{key}' holds a secret or another service's address, " +
                "which Nomad sets from an env file, and Nomad can't read that name from one. Such a name must start with " +
                "a letter or '_' and contain only letters, digits, '_', '.' and '/'. Rename the variable.");
        }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_./]*$")]
    private static partial Regex EnvFileKeyRegex();

    /// <summary>
    /// A host token (<c>svc</c>), one binding's host token (<c>svc</c>, <c>addr</c>) or a port token
    /// (<c>svc</c>, <c>label</c>, <c>port</c>).
    /// </summary>
    [GeneratedRegex("@@deployify-svc:(?<svc>.+?)@@|@@deployify-addr:(?<svc>[^:@]+):(?<addr>[A-Za-z0-9_]+)@@|@@deployify-port:(?<svc>[^:@]+):(?<label>[A-Za-z0-9_]+):(?<port>[0-9]+)@@")]
    private static partial Regex AnyTokenRegex();
}
