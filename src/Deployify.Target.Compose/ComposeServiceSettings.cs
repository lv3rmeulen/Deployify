using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Target.Compose;

/// <summary>
/// One service's settings on Docker Compose, from the AppHost (<c>WithDeployifyCompose</c>) or from the target's
/// <c>services</c> setting, keyed by its Aspire resource name, which wins:
/// <c>"services": { "api": { "memory": "512m" } }</c>. Any field of a Compose service that Deployify doesn't manage
/// itself can be set, by its name in the Compose file format.
/// </summary>
public sealed class ComposeServiceSettings
{
    /// <summary>The target's name in the manifest entry that <c>AddDeployify()</c> writes.</summary>
    public const string ManifestKey = "compose";

    /// <summary>The most CPUs a container gets, e.g. "0.5" (<c>cpus</c>).</summary>
    public string? Cpus { get; set; }

    /// <summary>The most memory a container gets, e.g. "512m" (<c>mem_limit</c>).</summary>
    public string? Memory { get; set; }

    /// <summary>The user the container runs as, e.g. "1000:1000" (<c>user</c>).</summary>
    public string? User { get; set; }

    /// <summary>When Compose pulls the image: <c>always</c>, <c>missing</c>, <c>never</c>, … (<c>pull_policy</c>).</summary>
    public string? PullPolicy { get; set; }

    /// <summary>Labels of the containers, for a reverse proxy such as Traefik, say.</summary>
    public Dictionary<string, string> Labels { get; set; } = [];

    /// <summary>
    /// Anything else of the service, by its name in the Compose file format: <c>cap_add</c>, <c>logging</c>, <c>extra_hosts</c>,
    /// <c>networks</c>, … Objects merge with what is there, other values replace it, and null removes it.
    /// </summary>
    public JsonObject Service { get; set; } = [];

    /// <summary>As the AppHost writes them into the manifest; <see cref="FromManifest"/> reads them back.</summary>
    public JsonObject ToManifest() => JsonSerializer.SerializeToNode(this, s_manifest)!.AsObject();

    private static readonly JsonSerializerOptions s_manifest = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The settings the AppHost gave <paramref name="resource"/>, or null.</summary>
    public static ComposeServiceSettings? FromManifest(AspireResource resource)
        => resource.Annotations is not null && resource.Annotations.TryGetValue(TargetSettings.Annotation(ManifestKey), out var json)
            ? JsonSerializer.Deserialize<ComposeServiceSettings>(json, s_manifest)
            : null;

    /// <summary>
    /// The settings as fields of the Compose service, checked. The properties above go before the same field in
    /// <see cref="Service"/>.
    /// </summary>
    internal JsonObject ToFields(string service)
    {
        var fields = Service?.DeepClone().AsObject() ?? [];
        foreach (var (field, why) in s_reserved)
        {
            if (fields.ContainsKey(field))
            {
                throw Invalid(service, $"set '{field}'. {why}");
            }
        }

        if ((fields["deploy"] as JsonObject)?.ContainsKey("replicas") == true)
        {
            throw Invalid(service, "set 'deploy.replicas'. Use WithReplicas in the AppHost, or count in serviceOverrides.");
        }

        if (fields["labels"] is JsonArray list)
        {
            // The short form: "name=value".
            fields["labels"] = new JsonObject(list.Select(l => (l?.ToString() ?? "").Split('=', 2))
                .Select(l => KeyValuePair.Create<string, JsonNode?>(l[0], l.Length > 1 ? l[1] : "")));
        }

        Set("cpus", Cpus);
        Set("mem_limit", Memory);
        Set("user", User);
        Set("pull_policy", PullPolicy);
        if (Labels is { Count: > 0 })
        {
            var labels = fields["labels"] as JsonObject;
            if (labels is null)
            {
                fields["labels"] = labels = [];
            }

            foreach (var (name, value) in Labels)
            {
                labels[name] = value;
            }
        }

        if ((fields["labels"] as JsonObject)?.FirstOrDefault(l => l.Key.StartsWith("com.docker.compose.", StringComparison.Ordinal)).Key is { } own)
        {
            throw Invalid(service, $"set the label '{own}', which Compose uses to find the service's containers.");
        }

        return fields;

        void Set(string field, string? value)
        {
            if (value is not null)
            {
                fields[field] = value;
            }
        }
    }

    private static readonly (string Field, string Why)[] s_reserved =
    [
        ("image", "It comes from the AppHost and the environment's image tag."),
        ("build", "Deployify builds the image before it runs Compose."),
        ("container_name", "Deployify finds the containers by the name Compose gives them."),
        ("environment", "Use WithEnvironment in the AppHost, or env in serviceOverrides."),
        ("env_file", "Use WithEnvironment in the AppHost, or env in serviceOverrides."),
        ("ports", "Use the endpoints in the AppHost, and WithExternalHttpEndpoints to publish them."),
        ("volumes", "Use WithVolume and WithBindMount in the AppHost, or compose.bindMounts."),
        ("configs", "Use WithContainerFiles or WithBindMount in the AppHost."),
        ("secrets", "Use a secret parameter with WithEnvironment in the AppHost."),
        ("depends_on", "Use WaitFor in the AppHost."),
        ("network_mode", "Services reach each other by name over the project's network. Use networks to add one."),
        ("profiles", "Use compose.generateProfiles."),
        ("scale", "Use WithReplicas in the AppHost, or count in serviceOverrides."),
        ("extends", "Deployify writes the whole service.")
    ];

    internal static InvalidOperationException Invalid(string service, string problem)
        => new($"The Compose settings of '{service}' {problem}");

    /// <summary>
    /// Resolves the placeholders (<c>{param.value}</c>) in every string, in place, and hands each value to <paramref name="write"/>
    /// for the text that goes into the compose file.
    /// </summary>
    internal static async Task ResolveAsync(JsonNode? node, Func<string, Task<ResolvedValue>> resolve, Func<ResolvedValue, string> write)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    if (o[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                    {
                        o[key] = write(await resolve(value.ToString()));
                    }
                    else
                    {
                        await ResolveAsync(o[key], resolve, write);
                    }
                }

                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                    {
                        a[i] = write(await resolve(value.ToString()));
                    }
                    else
                    {
                        await ResolveAsync(a[i], resolve, write);
                    }
                }

                break;
        }
    }
}
