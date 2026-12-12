using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Deployify.Core.Models;

namespace Deployify.Core.Services;

/// <summary>The <c>docker build</c> / <c>podman build</c> command for a Dockerfile build.</summary>
public static class DockerfileBuildCommands
{
    /// <summary>
    /// Throws when Deployify can't build the image: a build secret of a type it doesn't know or
    /// without a value, or a missing Dockerfile or context. Build arguments and secrets whose
    /// values come from parameters are checked when they're resolved, by
    /// <see cref="DockerfileBuildInputs.ResolveAsync"/>.
    /// </summary>
    public static void EnsureBuildable(string name, DockerfileBuild build)
    {
        foreach (var secret in build.Secrets)
        {
            switch (secret.Kind)
            {
                case BuildSecretKind.Unknown:
                    throw new InvalidOperationException(
                        $"'{name}': build secret '{secret.Name}' has type '{secret.Type ?? "(none)"}', which Deployify " +
                        "can't pass to the build. It passes 'env' and 'file' secrets.");
                case BuildSecretKind.Env when secret.Value is null:
                    throw new InvalidOperationException(
                        $"'{name}': build secret '{secret.Name}' has no value in the manifest.");
                case BuildSecretKind.File when string.IsNullOrEmpty(secret.Source):
                    throw new InvalidOperationException(
                        $"'{name}': build secret '{secret.Name}' names no file in the manifest.");
                case BuildSecretKind.File when !File.Exists(secret.Source):
                    throw new InvalidOperationException(
                        $"'{name}': the file for build secret '{secret.Name}', '{secret.Source}', does not exist.");
            }
        }

        if (!Directory.Exists(build.Context))
        {
            throw new InvalidOperationException($"'{name}': build context '{build.Context}' does not exist.");
        }

        if (!File.Exists(build.Dockerfile))
        {
            throw new InvalidOperationException($"'{name}': Dockerfile '{build.Dockerfile}' does not exist.");
        }
    }

    /// <summary>
    /// <c>build --platform os/arch -f Dockerfile -t reference [--build-arg K=V]... [--secret id=…]... context</c>,
    /// one list item per argument. Build arguments and secrets come from <paramref name="inputs"/>
    /// when given, so values that refer to parameters are resolved; without it the manifest's
    /// literal build arguments are used. An <c>env</c> secret is passed as
    /// <c>--secret id=NAME,env=VARIABLE</c>, with its value in
    /// <see cref="DockerfileBuildInputs.Environment"/>, so it never appears on the command line.
    /// </summary>
    public static IReadOnlyList<string> BuildArgs(
        DockerfileBuild build, string reference, string os, string arch, DockerfileBuildInputs? inputs = null)
    {
        var args = new List<string> { "build", "--platform", Platform(os, arch), "-f", build.Dockerfile, "-t", reference };
        foreach (var (key, value) in (inputs?.Args ?? build.Args).OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            args.Add("--build-arg");
            args.Add($"{key}={value}");
        }

        foreach (var secret in inputs?.Secrets ?? [])
        {
            args.Add("--secret");
            args.Add(secret.Variable is not null
                ? $"id={secret.Name},env={secret.Variable}"
                : $"id={secret.Name}," + CsvField($"src={secret.File}"));
        }

        args.Add(build.Context);
        return args;
    }

    /// <summary>
    /// <c>--secret</c> takes comma-separated fields, read as CSV: a field with a comma or a quote
    /// in it (a path, say) is quoted, with its quotes doubled.
    /// </summary>
    private static string CsvField(string field)
        => field.Contains(',') || field.Contains('"') ? $"\"{field.Replace("\"", "\"\"")}\"" : field;

    /// <summary>
    /// The container platform for the .NET-style OS and architecture Deployify is configured with
    /// (<c>linux</c> + <c>x64</c> → <c>linux/amd64</c>), so built images match the projects' images.
    /// </summary>
    public static string Platform(string os, string arch)
        => $"{os.Trim().ToLowerInvariant()}/" + arch.Trim().ToLowerInvariant() switch
        {
            "x64" or "amd64" => "amd64",
            "arm64" or "aarch64" => "arm64",
            "arm" => "arm/v7",
            "x86" => "386",
            var other => other
        };
}
