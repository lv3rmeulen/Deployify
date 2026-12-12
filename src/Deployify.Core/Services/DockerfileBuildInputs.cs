using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.Services;

/// <summary>One build secret as it is passed to <c>docker build</c>: through an environment variable or a file.</summary>
/// <param name="Name">The secret's id in the Dockerfile.</param>
/// <param name="Variable">For an <c>env</c> secret, the variable the build reads it from.</param>
/// <param name="File">For a <c>file</c> secret, the file's absolute path.</param>
public sealed record BuildSecretArgument(string Name, string? Variable, string? File);

/// <summary>
/// The build arguments and build secrets of one Dockerfile build, with every value that refers
/// to a parameter resolved, ready for <see cref="DockerfileBuildCommands.BuildArgs"/>.
/// </summary>
public sealed class DockerfileBuildInputs
{
    /// <summary>Prefix of the variables that carry <c>env</c> secrets into the build.</summary>
    public const string VariablePrefix = "DEPLOYIFY_BUILD_SECRET_";

    private DockerfileBuildInputs(
        IReadOnlyDictionary<string, string> args, IReadOnlyList<BuildSecretArgument> secrets,
        IReadOnlyDictionary<string, string?> environment)
    {
        Args = args;
        Secrets = secrets;
        Environment = environment;
    }

    /// <summary>Build arguments by name, resolved.</summary>
    public IReadOnlyDictionary<string, string> Args { get; }

    /// <summary>Build secrets, in the manifest's order.</summary>
    public IReadOnlyList<BuildSecretArgument> Secrets { get; }

    /// <summary>
    /// Variables to start the build with: the value of every <c>env</c> secret, by
    /// <see cref="BuildSecretArgument.Variable"/>. Values only ever travel this way, never on
    /// the command line.
    /// </summary>
    public IReadOnlyDictionary<string, string?> Environment { get; }

    /// <summary>
    /// Resolves the build arguments and secrets of <paramref name="build"/> against
    /// <paramref name="parameters"/>. A build runs before anything is deployed, so a value may
    /// refer to parameters, and to values (<c>value.v0</c>) made of literals and parameters, but
    /// not to endpoints or connection strings. Throws, listing every problem, when a value
    /// refers to something else or to a parameter without a value.
    /// </summary>
    /// <param name="name">The resource, for messages.</param>
    /// <param name="logger">Warned when a build argument gets a secret parameter's value.</param>
    public static async Task<DockerfileBuildInputs> ResolveAsync(
        string name, DockerfileBuild build, AspireManifest manifest, IParameterSource parameters,
        ILogger logger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(parameters);

        var resolver = new ExpressionResolver(manifest,
            new Dictionary<(string Resource, string Binding), int>(), new EndpointStrategy(), parameters);
        var problems = new List<string>();

        async Task<string?> ResolveAsync(string what, string template)
        {
            var parsed = ExpressionTemplate.Parse(template);
            var before = problems.Count;
            foreach (var reference in parsed.References)
            {
                CheckBuildTime(name, what, reference, manifest, problems, depth: 0);
            }

            if (problems.Count > before)
            {
                return null;
            }

            var value = await resolver.ResolveAsync(parsed, ct);
            if (!value.IsFullyResolved)
            {
                foreach (var placeholder in value.UnresolvedPlaceholders.Distinct(StringComparer.Ordinal))
                {
                    problems.Add(MissingValue(name, what, placeholder, manifest));
                }

                return null;
            }

            if (what.StartsWith("build argument", StringComparison.Ordinal) && value.IsSecret)
            {
                logger.LogWarning(
                    "'{Name}': {What} gets the value of a secret parameter, and build arguments are kept in the " +
                    "image's history. Pass it as a build secret (WithBuildSecret) instead.", name, what);
            }

            return value.Render();
        }

        var args = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, template) in build.Args)
        {
            if (await ResolveAsync($"build argument '{key}'", template) is { } value)
            {
                args[key] = value;
            }
        }

        var secrets = new List<BuildSecretArgument>();
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var secret in build.Secrets)
        {
            switch (secret.Kind)
            {
                case BuildSecretKind.Env when secret.Value is not null:
                    if (await ResolveAsync($"build secret '{secret.Name}'", secret.Value) is { } value)
                    {
                        var variable = VariablePrefix + secrets.Count;
                        environment[variable] = value;
                        secrets.Add(new BuildSecretArgument(secret.Name, variable, null));
                    }

                    break;
                case BuildSecretKind.File when !string.IsNullOrEmpty(secret.Source):
                    secrets.Add(new BuildSecretArgument(secret.Name, null, secret.Source));
                    break;
                default:
                    // EnsureBuildable reports these before anything is resolved.
                    throw new InvalidOperationException(
                        $"'{name}': build secret '{secret.Name}' can't be passed to the build.");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(System.Environment.NewLine, problems));
        }

        return new DockerfileBuildInputs(args, secrets, environment);
    }

    /// <summary>
    /// Adds a problem when <paramref name="reference"/> points at something that only exists once
    /// the app is deployed. Parameters are fine; values are followed to what they're made of.
    /// </summary>
    private static void CheckBuildTime(
        string name, string what, ReferenceSegment reference, AspireManifest manifest, List<string> problems, int depth)
    {
        if (!manifest.Resources.TryGetValue(reference.Resource, out var target))
        {
            return; // the resolver reports it as unresolved
        }

        if (target.Type == ResourceTypes.Parameter)
        {
            return;
        }

        if (target.Type == ResourceTypes.Value && depth < 8)
        {
            if (target.ExtensionData is not null &&
                target.ExtensionData.TryGetValue("value", out var v) &&
                v.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                foreach (var inner in ExpressionTemplate.Parse(v.GetString()!).References)
                {
                    CheckBuildTime(name, what, inner, manifest, problems, depth + 1);
                }
            }

            return;
        }

        problems.Add(
            $"'{name}': {what} refers to {reference.Placeholder}, which only exists once the app is deployed. " +
            "A build can use parameters and literal values.");
    }

    private static string MissingValue(string name, string what, string placeholder, AspireManifest manifest)
    {
        var parameter = ExpressionTemplate.Parse(placeholder).References.FirstOrDefault()?.Resource;
        if (parameter is null || !manifest.Resources.TryGetValue(parameter, out var resource) ||
            resource.Type != ResourceTypes.Parameter)
        {
            return $"'{name}': {what} refers to {placeholder}, which can't be resolved.";
        }

        var variable = EnvironmentParameterSource.VariableNames(parameter).Last();
        return $"'{name}': {what} uses parameter '{parameter}', which has no value. Set the {variable} " +
               $"environment variable, or add \"{parameter}\": \"env:NAME\" to the environment's parameters.";
    }
}
