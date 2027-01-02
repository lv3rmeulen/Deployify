using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Publishing;
using Deployify.Core.Expressions;
using Deployify.Core.Models;

namespace Deployify.Hosting;

/// <summary>
/// Reads the files <c>WithContainerFiles</c> gives containers, for the Deployify resource's manifest entry. A file that
/// comes from disk is written as its path, and loading the manifest reads it. A file the AppHost makes up is written as its text, in
/// which the values of secret parameters become placeholders: they stay out of the manifest, and the
/// environment's own value is used.
/// </summary>
internal static class DeployifyContainerFiles
{
    private const UnixFileMode DefaultUmask = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    private const UnixFileMode MaxFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite;

    /// <summary>A secret shorter than this could be part of any word, so it isn't looked for.</summary>
    private const int MinSecretLength = 4;

    /// <summary>How long the callback, or a parameter's value, may take. A parameter without a value can wait for one forever.</summary>
    internal static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public static async Task<JsonObject> ReadAsync(ManifestPublishingContext context, IReadOnlyCollection<IResource> resources)
    {
        var result = new JsonObject();
        IReadOnlyList<(string Value, string Placeholder)>? secrets = null;
        foreach (var resource in resources.Where(r => !r.IsExcludedFromPublish()).OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            var annotations = resource.Annotations.OfType<ContainerFileSystemCallbackAnnotation>().ToList();
            if (annotations.Count == 0)
            {
                continue;
            }

            secrets ??= await SecretsAsync(resources, context.CancellationToken);
            var set = new ContainerFileSet();
            foreach (var annotation in annotations)
            {
                try
                {
                    var items = await annotation.Callback(
                            new ContainerFileSystemCallbackContext { Model = resource, Services = context.ExecutionContext.Services },
                            context.CancellationToken)
                        .WaitAsync(Timeout, context.CancellationToken);
                    Add(set, items, annotation, annotation.DestinationPath, annotation.DefaultOwner, annotation.DefaultGroup, context, secrets);
                }
                catch (Exception ex) when (!context.CancellationToken.IsCancellationRequested)
                {
                    set.Problems.Add($"the files for {annotation.DestinationPath} are left out: {ex.Message.TrimEnd('.')}.");
                }
            }

            if (set.Files.Count > 0 || set.Problems.Count > 0)
            {
                result[resource.Name] = JsonSerializer.SerializeToNode(set, ContainerFiles.JsonOptions);
            }
        }

        return result;
    }

    private static void Add(
        ContainerFileSet set, IEnumerable<ContainerFileSystemItem> items, ContainerFileSystemCallbackAnnotation annotation,
        string directory, int? owner, int? group, ManifestPublishingContext context, IReadOnlyList<(string Value, string Placeholder)> secrets)
    {
        foreach (var item in items)
        {
            var path = $"{directory.TrimEnd('/')}/{item.Name}";
            if (item is ContainerDirectory folder)
            {
                Add(set, folder.Entries, annotation, path, item.Owner ?? owner, item.Group ?? group, context, secrets);
                continue;
            }

            if (item is not ContainerFileBase file)
            {
                set.Problems.Add($"{path} is left out: Deployify doesn't know {item.GetType().Name}.");
                continue;
            }

            if (file is ContainerOpenSSLCertificateFile)
            {
                set.Problems.Add($"{path} has no OpenSSL link (its subject hash), which Aspire makes when it runs the container itself.");
            }

            var mode = item.Mode != 0 ? item.Mode : MaxFileMode & ~(annotation.Umask ?? DefaultUmask);
            set.Files.RemoveAll(f => f.Path == path); // the last one wins, as when they are copied one by one
            set.Files.Add(new ContainerFileEntry
            {
                Path = path,
                Source = string.IsNullOrEmpty(file.SourcePath) ? null : context.GetManifestRelativePath(file.SourcePath),
                Content = string.IsNullOrEmpty(file.SourcePath) ? WithPlaceholders(file.Contents ?? "", secrets) : null,
                Mode = Convert.ToString((int)mode, 8).PadLeft(4, '0'),
                Uid = item.Owner ?? owner ?? 0,
                Gid = item.Group ?? group ?? 0
            });
        }
    }

    /// <summary>The values of the AppHost's secret parameters, longest first, so that one inside another isn't replaced first.</summary>
    private static async Task<IReadOnlyList<(string Value, string Placeholder)>> SecretsAsync(IEnumerable<IResource> resources, CancellationToken ct)
    {
        var secrets = new List<(string Value, string Placeholder)>();
        foreach (var parameter in resources.OfType<ParameterResource>().Where(p => p.Secret))
        {
            try
            {
                if (await parameter.GetValueAsync(ct).AsTask().WaitAsync(Timeout, ct) is { Length: >= MinSecretLength } value)
                {
                    secrets.Add((value, parameter.ValueExpression));
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Without a value, no file can hold it: a callback that needs it fails, which is reported there.
            }
        }

        return [.. secrets.OrderByDescending(s => s.Value.Length)];
    }

    /// <summary>The text as an expression: secrets become placeholders, and everything else stays as it is.</summary>
    internal static string WithPlaceholders(string text, IReadOnlyList<(string Value, string Placeholder)> secrets)
    {
        for (var i = 0; i < secrets.Count; i++)
        {
            if (text.Contains(secrets[i].Value, StringComparison.Ordinal))
            {
                var rest = secrets.Skip(i + 1).ToList();
                return string.Join(secrets[i].Placeholder, text.Split(secrets[i].Value).Select(part => WithPlaceholders(part, rest)));
            }
        }

        return ExpressionTemplate.Escape(text);
    }
}
