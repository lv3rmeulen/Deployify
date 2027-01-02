using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Deployify.Core.Models;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// Dapr component files for ECS tasks. <c>dapr.componentsPath</c> is a folder on the machine that runs Deployify, which
/// the task can't see, so its <c>.yaml</c> files go into the task definition: a small container writes them to a volume
/// the sidecar reads them from (<see cref="MountPath"/>), and the sidecar starts once it has.
/// </summary>
public static class EcsDaprComponents
{
    /// <summary>Where the sidecar reads the components from.</summary>
    public const string MountPath = "/dapr-components";

    /// <summary>The task volume the files are written to.</summary>
    public const string Volume = "dapr-components";

    /// <summary>The image of the container that writes them: a shell and <c>base64</c> is all it needs.</summary>
    public const string WriterImage = "public.ecr.aws/docker/library/busybox:1.37";

    /// <summary>
    /// The component files (name, content with LF line endings) in <c>dapr.componentsPath</c>, a folder next to
    /// deployify-state.json or an absolute path; none without the setting. Throws when the folder doesn't exist.
    /// </summary>
    public static IReadOnlyList<(string Name, string Content)> Read(DaprConfig dapr, string? stateDirectory)
    {
        if (string.IsNullOrWhiteSpace(dapr.ComponentsPath))
        {
            return [];
        }

        var folder = Path.GetFullPath(Path.Combine(stateDirectory ?? Directory.GetCurrentDirectory(), dapr.ComponentsPath));
        if (!Directory.Exists(folder))
        {
            throw new InvalidOperationException(
                $"The Dapr components folder '{dapr.ComponentsPath}' ({folder}) doesn't exist. On ECS it is a folder on this machine, " +
                "whose .yaml files go into each task definition.");
        }

        return
        [
            .. Directory.GetFiles(folder)
                .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .Select(f => (SafeName(Path.GetFileName(f)), File.ReadAllText(f).Replace("\r\n", "\n", StringComparison.Ordinal)))
        ];
    }

    /// <summary>The writer's shell command: each file base64-encoded, so no quoting can break it.</summary>
    public static string Script(IReadOnlyList<(string Name, string Content)> files)
        => "set -e; " + string.Join("; ", files.Select(f =>
            $"printf %s '{Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Content))}' | base64 -d > {MountPath}/{f.Name}"));

    private static string SafeName(string name) => new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_')]);
}
