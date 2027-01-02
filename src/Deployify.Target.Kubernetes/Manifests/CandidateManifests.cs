using System.Collections.Generic;
using System.IO;
using System.Linq;
using YamlDotNet.RepresentationModel;

namespace Deployify.Target.Kubernetes.Manifests;

/// <summary>
/// The objects of a canary or blue-green candidate, made from the service's own generated objects
/// so the candidate runs exactly what a plain apply would run. Each is edited as a YAML tree,
/// which keeps every value and its quoting as generated.
/// </summary>
internal static class CandidateManifests
{
    /// <summary>Label on every candidate object: the service it is a candidate of.</summary>
    public const string CandidateOfLabel = "deployify/candidate-of";

    /// <summary>Label telling canary pods apart from the service's own pods.</summary>
    public const string TrackLabel = "deployify/track";

    /// <summary>
    /// The Deployment <paramref name="deploymentYaml"/>, renamed to <paramref name="name"/>.
    /// A canary keeps the <c>app</c> label, so the service's Service sends it a share of the traffic,
    /// and adds <see cref="TrackLabel"/> to its selector. A preview gets <c>app: {name}</c>, so it gets
    /// no traffic until the Service's selector is switched to it.
    /// </summary>
    public static string Deployment(
        string deploymentYaml, string service, string name, bool preview, int replicas,
        string? configMapName, string originalConfigMapName, string? secretName = null, string? originalSecretName = null)
    {
        var (stream, root) = Load(deploymentYaml);
        var metadata = Map(root, "metadata");
        metadata.Children[new YamlScalarNode("name")] = new YamlScalarNode(name);
        Labels(metadata, service);

        var spec = Map(root, "spec");
        spec.Children[new YamlScalarNode("replicas")] = new YamlScalarNode(replicas.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var matchLabels = Map(Map(spec, "selector"), "matchLabels");
        var template = Map(spec, "template");
        var podLabels = Map(Map(template, "metadata"), "labels");

        if (preview)
        {
            matchLabels.Children[new YamlScalarNode("app")] = new YamlScalarNode(name);
            podLabels.Children[new YamlScalarNode("app")] = new YamlScalarNode(name);
        }
        else
        {
            matchLabels.Children[new YamlScalarNode(TrackLabel)] = new YamlScalarNode("canary");
            podLabels.Children[new YamlScalarNode(TrackLabel)] = new YamlScalarNode("canary");
        }

        podLabels.Children[new YamlScalarNode(CandidateOfLabel)] = new YamlScalarNode(service);

        // A service's own settings can add sidecars and init containers, which may read its configuration too.
        List<YamlMappingNode> containers = [.. new[] { "initContainers", "containers" }
            .Select(list => Child(Map(template, "spec"), list)).OfType<YamlSequenceNode>().SelectMany(list => list.Children).OfType<YamlMappingNode>()];

        if (secretName is not null && originalSecretName is not null)
        {
            foreach (var container in containers)
            {
                RenameSecretReferences(container, originalSecretName, secretName);
            }
        }

        if (configMapName is not null)
        {
            foreach (var container in containers)
            {
                if (Child(container, "envFrom") is not YamlSequenceNode envFrom)
                {
                    continue;
                }

                foreach (var source in envFrom.Children.OfType<YamlMappingNode>())
                {
                    if (Child(source, "configMapRef") is YamlMappingNode reference &&
                        Child(reference, "name") is YamlScalarNode { Value: { } current } && current == originalConfigMapName)
                    {
                        reference.Children[new YamlScalarNode("name")] = new YamlScalarNode(configMapName);
                    }
                }
            }
        }

        return Save(stream);
    }

    /// <summary>
    /// Points a container's <c>envFrom.secretRef</c> and <c>env[].valueFrom.secretKeyRef</c> at <paramref name="to"/>
    /// where they name <paramref name="from"/>: the candidate reads the new values from its own copy.
    /// </summary>
    private static void RenameSecretReferences(YamlMappingNode container, string from, string to)
    {
        if (Child(container, "envFrom") is YamlSequenceNode envFrom)
        {
            foreach (var source in envFrom.Children.OfType<YamlMappingNode>())
            {
                Rename(Child(source, "secretRef") as YamlMappingNode);
            }
        }

        if (Child(container, "env") is YamlSequenceNode env)
        {
            foreach (var variable in env.Children.OfType<YamlMappingNode>())
            {
                if (Child(variable, "valueFrom") is YamlMappingNode valueFrom)
                {
                    Rename(Child(valueFrom, "secretKeyRef") as YamlMappingNode);
                }
            }
        }

        void Rename(YamlMappingNode? reference)
        {
            if (reference is not null && Child(reference, "name") is YamlScalarNode { Value: { } current } && current == from)
            {
                reference.Children[new YamlScalarNode("name")] = new YamlScalarNode(to);
            }
        }
    }

    /// <summary>The service's ConfigMap under <paramref name="name"/>, so the candidate reads the new values and the running pods keep theirs.</summary>
    public static string ConfigMap(string configMapYaml, string service, string name)
    {
        var (stream, root) = Load(configMapYaml);
        var metadata = Map(root, "metadata");
        metadata.Children[new YamlScalarNode("name")] = new YamlScalarNode(name);
        Labels(metadata, service);
        return Save(stream);
    }

    /// <summary>
    /// The service's Service under <paramref name="name"/>, selecting the preview's pods. Without the
    /// serving-certificate annotation: OpenShift's service CA issues one Service per Secret, and the
    /// preview's pods mount the certificate of the service's own Service, which the Route uses once
    /// its selector is switched.
    /// </summary>
    public static string PreviewService(string serviceYaml, string service, string name)
    {
        var (stream, root) = Load(serviceYaml);
        var metadata = Map(root, "metadata");
        metadata.Children[new YamlScalarNode("name")] = new YamlScalarNode(name);
        if (metadata.Children.TryGetValue(new YamlScalarNode("annotations"), out var node) && node is YamlMappingNode annotations)
        {
            annotations.Children.Remove(new YamlScalarNode(KubernetesManifestGenerator.ServingCertificateAnnotation));
            if (annotations.Children.Count == 0)
            {
                metadata.Children.Remove(new YamlScalarNode("annotations"));
            }
        }

        Labels(metadata, service);
        Map(Map(root, "spec"), "selector").Children[new YamlScalarNode("app")] = new YamlScalarNode(name);
        return Save(stream);
    }

    /// <summary>A copy of <paramref name="yaml"/> with <c>metadata.name</c> set to <paramref name="name"/>.</summary>
    public static string Renamed(string yaml, string name)
    {
        var (stream, root) = Load(yaml);
        Map(root, "metadata").Children[new YamlScalarNode("name")] = new YamlScalarNode(name);
        return Save(stream);
    }

    /// <summary>A Deployment without <c>spec.replicas</c>, for a controller (Flagger) that owns the count.</summary>
    public static string WithoutReplicas(string deploymentYaml)
    {
        var (stream, root) = Load(deploymentYaml);
        Map(root, "spec").Children.Remove(new YamlScalarNode("replicas"));
        return Save(stream);
    }

    /// <summary>An autoscaler that scales the object of <paramref name="apiVersion"/> and <paramref name="kind"/> with the service's name.</summary>
    public static string ScaleTarget(string autoscalerYaml, string apiVersion, string kind)
    {
        var (stream, root) = Load(autoscalerYaml);
        var target = Map(Map(root, "spec"), "scaleTargetRef");
        target.Children[new YamlScalarNode("apiVersion")] = new YamlScalarNode(apiVersion);
        target.Children[new YamlScalarNode("kind")] = new YamlScalarNode(kind);
        return Save(stream);
    }

    private static void Labels(YamlMappingNode metadata, string service)
        => Map(metadata, "labels").Children[new YamlScalarNode(CandidateOfLabel)] = new YamlScalarNode(service);

    private static (YamlStream Stream, YamlMappingNode Root) Load(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (stream, (YamlMappingNode)stream.Documents[0].RootNode);
    }

    private static string Save(YamlStream stream)
    {
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        // YamlStream ends a document with "...": harmless, but noisy in logs.
        var text = writer.ToString().ReplaceLineEndings("\n");
        return text.EndsWith("...\n", System.StringComparison.Ordinal) ? text[..^4] : text;
    }

    private static YamlNode? Child(YamlMappingNode node, string key)
        => node.Children.TryGetValue(new YamlScalarNode(key), out var child) ? child : null;

    private static YamlMappingNode Map(YamlMappingNode node, string key)
    {
        if (Child(node, key) is YamlMappingNode existing)
        {
            return existing;
        }

        var created = new YamlMappingNode();
        node.Children[new YamlScalarNode(key)] = created;
        return created;
    }
}
