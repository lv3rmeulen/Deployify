using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.Processes;
using Microsoft.Extensions.Logging;

namespace Deployify.Core.Services;

/// <summary>
/// Builds the images Deployify owns and pushes them to the configured registry: .NET projects
/// with the SDK's container support, Dockerfile builds with docker or podman. The content digest
/// of every pushed image is recorded in <see cref="EnvironmentConfig.PublishedImages"/>, so the
/// artifacts generated afterwards can pin it. With <see cref="EnvironmentConfig.Signing"/> enabled, every
/// pushed image is signed with cosign, by digest. With <see cref="EnvironmentConfig.Sbom"/> enabled, every
/// built image also gets an SBOM, attached to the pushed image as a signed attestation.
/// </summary>
public partial class Publisher(ILogger<Publisher> logger) : IPublisher
{
    /// <summary>Starts dotnet, docker and podman. Replaced in tests.</summary>
    internal IProcessRunner Runner { get; init; } = ProcessRunner.Default;

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>An image publish built: pushed to a registry, or kept in the local store.</summary>
    private sealed record BuiltImage(string Name, string Repository, string Tag, bool Pushed, string? Digest);

    public async Task PublishAsync(AspireManifest manifest, EnvironmentConfig config,
        string appHostDirectory, CancellationToken ct = default)
    {
        // Containers with an image are pulled as they are. With nothing to build, don't require a
        // container runtime: a container-only app publishes nothing.
        var builds = manifest.Resources
            .Where(r => r.Value.DockerfileBuild is not null)
            .Select(r => (Name: r.Key, Build: r.Value.DockerfileBuild!))
            .ToList();
        if (!manifest.Resources.Values.Any(r => r.IsProject && r.Path is not null) && builds.Count == 0)
        {
            logger.LogInformation("No .NET projects or Dockerfile builds in the manifest; nothing to publish.");
            return;
        }

        // Check what a build can't do before spending minutes on the others, and resolve the
        // parameters its build arguments and secrets use, so a missing value stops the publish
        // before anything is built.
        foreach (var (name, build) in builds)
        {
            DockerfileBuildCommands.EnsureBuildable(name, build);
        }

        var inputs = new Dictionary<string, DockerfileBuildInputs>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var (name, build) in builds)
        {
            try
            {
                inputs[name] = await DockerfileBuildInputs.ResolveAsync(
                    name, build, manifest, Expressions.ParameterResolution.For(config), logger, ct);
            }
            catch (InvalidOperationException ex)
            {
                problems.Add(ex.Message);
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, problems));
        }

        var sbom = config.Sbom.Enabled ? new SbomAttester(Runner, logger) : null;
        if (sbom is not null)
        {
            await sbom.EnsureToolsAsync(config.Sbom, attest: !string.IsNullOrEmpty(config.ContainerRegistry), ct);
        }

        var signer = await PrepareSigningAsync(config, appHostDirectory, ct);

        var runtime = await ResolveRuntimeAsync(config.ContainerRuntime, ct);

        // Pre-flight: fail fast with a clear message before attempting to publish.
        // dotnet publish -t:PublishContainer talks to the daemon via a named pipe and
        // gives an opaque IOException if it isn't running.
        if (!await IsRuntimeReachableAsync(runtime, ct))
        {
            var hint = runtime == ContainerRuntime.Docker
                ? "Start Docker Desktop and try again, or set containerRuntime: Podman in your environment config."
                : "Ensure Podman is running and try again.";
            throw new InvalidOperationException(
                $"{runtime} daemon is not reachable. {hint}");
        }

        var runtimeArg = runtime == ContainerRuntime.Podman
            ? " -p:LocalRegistry=podman"
            : string.Empty;

        // Pass the daemon socket explicitly so Microsoft.NET.Build.Containers finds it
        // without probing, which avoids the opaque "pipe has been ended" error.
        var socketArg = GetContainerDaemonSocketArg(runtime);
        var built = new List<BuiltImage>();

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsProject || resource.Path is null)
            {
                continue;
            }

            var projectPath = ResolveProjectPath(appHostDirectory, resource.Path!);
            var tag = config.ServiceOverrides.TryGetValue(name, out var ov) && ov.ImageTag is not null
                ? ov.ImageTag : config.ImageTag;
            // ContainerRegistry must be set explicitly for the SDK to actually push —
            // ContainerImageName alone only loads the image into the local Docker daemon.
            //
            // config.ContainerRegistry holds the full prefix the user configured, e.g.:
            //   "lukvermeulen/test"           → Docker Hub, repository "lukvermeulen/test/{name}"
            //   "myregistry.azurecr.io"       → registry "myregistry.azurecr.io", repository "{name}"
            //   "myregistry.azurecr.io/myorg" → registry "myregistry.azurecr.io", repository "myorg/{name}"
            string registryArg;
            string repository;
            if (config.ContainerRegistry is null)
            {
                registryArg = string.Empty;
                repository = name;
            }
            else
            {
                var firstSegment = config.ContainerRegistry.Split('/')[0];
                var looksLikeHostname = firstSegment.Contains('.') || firstSegment.Contains(':');
                if (looksLikeHostname)
                {
                    registryArg = $" -p:ContainerRegistry={firstSegment}";
                    var rest = config.ContainerRegistry[firstSegment.Length..].TrimStart('/');
                    repository = string.IsNullOrEmpty(rest) ? name : $"{rest}/{name}";
                }
                else
                {
                    // Docker Hub: no hostname, push to docker.io implicitly
                    registryArg = " -p:ContainerRegistry=docker.io";
                    repository = $"{config.ContainerRegistry.TrimEnd('/')}/{name}";
                }
            }

            logger.LogInformation("Publishing '{Name}' → {Repository}:{Tag} (runtime: {Runtime})...",
                name, repository, tag, runtime);
            var result = (await Runner.RunAsync(new ProcessSpec("dotnet",
                    BuildPublishArgs(projectPath, config.ContainerOs, config.ContainerArch, repository, tag,
                        registryArg, runtimeArg, socketArg, "-getProperty:GeneratedContainerDigest", "-getProperty:GeneratedContainerNames")) { Log = logger }, ct))
                .EnsureSuccess("dotnet publish");

            // A digest means something only for an image in a registry: a local image is referenced by tag.
            var pushed = registryArg.Length > 0;
            var digest = pushed ? RecordDigest(config, name, tag, ReadSdkDigest(result.Stdout)) : null;
            built.Add(new BuiltImage(name, ServiceImage.Repository(name, config), tag, pushed, digest));
        }

        foreach (var (name, build) in builds)
        {
            built.Add(await BuildDockerfileAsync(name, build, inputs[name], config, runtime, ct));
        }

        if (signer is not null)
        {
            await SignAsync(signer, built, config, appHostDirectory, ct);
        }

        if (sbom is not null)
        {
            await AttachSbomsAsync(sbom, built, config, runtime, appHostDirectory, ct);
        }
    }

    /// <summary>
    /// The signer when <c>signing.enabled</c> applies to this publish, after checking cosign is
    /// installed and a key file exists, so publish stops before building rather than after pushing
    /// unsigned images. Null when signing is off, or there's no registry to push signatures to.
    /// </summary>
    private async Task<ImageSigner?> PrepareSigningAsync(EnvironmentConfig config, string appHostDirectory, CancellationToken ct)
    {
        if (!config.Signing.Enabled)
        {
            return null;
        }

        if (string.IsNullOrEmpty(config.ContainerRegistry))
        {
            logger.LogWarning("signing.enabled is set, but there's no containerRegistry: images stay local and aren't signed.");
            return null;
        }

        var signer = new ImageSigner(Runner, logger);
        await signer.EnsureAvailableAsync("signing.enabled is set", ct);
        if (SbomAttester.ResolveKey(config.Signing.Key, appHostDirectory) is { } key &&
            !key.Contains("://", StringComparison.Ordinal) && !File.Exists(key))
        {
            throw new InvalidOperationException($"signing.key is {config.Signing.Key}, but there's no key file at {key}.");
        }

        return signer;
    }

    /// <summary>
    /// Signs every pushed image by its digest. An image whose digest couldn't be read isn't signed
    /// by tag, which could sign whatever the tag points at by then: publish fails instead, after
    /// signing the others, since an unsigned image would fail <c>--require-signature</c> later anyway.
    /// </summary>
    private async Task SignAsync(ImageSigner signer, IReadOnlyList<BuiltImage> built, EnvironmentConfig config,
        string appHostDirectory, CancellationToken ct)
    {
        var key = SbomAttester.ResolveKey(config.Signing.Key, appHostDirectory);
        var unknown = new List<string>();
        foreach (var image in built.Where(i => i.Pushed))
        {
            if (image.Digest is null)
            {
                unknown.Add(image.Name);
                continue;
            }

            var reference = $"{image.Repository}@{image.Digest}";
            await signer.SignAsync(image.Name, reference, key, ct);
            logger.LogInformation("Signed '{Name}': {Reference}.", image.Name, reference);
        }

        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"Couldn't read the pushed digest of {string.Join(", ", unknown)}, so {(unknown.Count == 1 ? "it isn't" : "they aren't")} " +
                "signed: signing by tag could sign whatever the tag points at by then. Publish again.");
        }
    }

    /// <summary>
    /// Generates an SBOM for each built image into <c>{outputPath}/sbom/</c> and, for an image in a
    /// registry, attests it to the pushed digest. A pushed image is scanned from the registry by
    /// digest, so the SBOM describes exactly what was pushed; a local image from the local store.
    /// </summary>
    private async Task AttachSbomsAsync(SbomAttester sbom, IReadOnlyList<BuiltImage> built, EnvironmentConfig config,
        ContainerRuntime runtime, string appHostDirectory, CancellationToken ct)
    {
        var options = config.Sbom;
        var directory = Path.Combine(appHostDirectory, config.OutputPath, "sbom");
        var platform = DockerfileBuildCommands.Platform(config.ContainerOs, config.ContainerArch);
        // Without its own key, the SBOM is signed like the image.
        var key = SbomAttester.ResolveKey(
            string.IsNullOrWhiteSpace(options.Key) && config.Signing.Enabled ? config.Signing.Key : options.Key,
            appHostDirectory);
        var localScheme = runtime == ContainerRuntime.Podman ? "podman" : "docker";

        foreach (var image in built)
        {
            var source = image switch
            {
                { Pushed: true, Digest: not null } => $"registry:{image.Repository}@{image.Digest}",
                { Pushed: true } => $"registry:{ImageReference.Format(image.Repository, image.Tag)}",
                _ => $"{localScheme}:{ImageReference.Format(image.Repository, image.Tag)}"
            };
            var file = await sbom.GenerateAsync(image.Name, source, platform, options.Format, directory, ct);

            if (!options.Attest)
            {
                logger.LogInformation("SBOM for '{Name}': {File}", image.Name, file);
            }
            else if (!image.Pushed)
            {
                logger.LogInformation("SBOM for '{Name}': {File}. It is a local image, so there is nothing to attest it to.",
                    image.Name, file);
            }
            else if (image.Digest is null)
            {
                // Attesting by tag could attach the SBOM to whatever the tag points at by then.
                logger.LogWarning("SBOM for '{Name}': {File}. Not attested: its digest is unknown.", image.Name, file);
            }
            else
            {
                await sbom.AttestAsync(image.Name, $"{image.Repository}@{image.Digest}", options.Format, file, key, ct);
                logger.LogInformation("SBOM for '{Name}' attested to {Repository}@{Digest}.", image.Name, image.Repository, image.Digest);
            }
        }
    }

    /// <summary>
    /// The digest in <c>dotnet publish</c> output. Asked for with two <c>-getProperty</c> switches,
    /// MSBuild prints both properties as JSON after the build. Null when it isn't there.
    /// </summary>
    internal static string? ReadSdkDigest(string output)
        => SdkDigestPattern().Match(output) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>The digest in <c>docker push</c> output (<c>latest: digest: sha256:… size: 1234</c>), or null.</summary>
    internal static string? ReadPushDigest(string output)
        => PushDigestPattern().Matches(output) is { Count: > 0 } all ? all[^1].Groups[1].Value : null;

    /// <summary>Records the digest and returns it, or warns and returns null when it couldn't be read.</summary>
    private string? RecordDigest(EnvironmentConfig config, string name, string tag, string? digest)
    {
        var repository = ServiceImage.Repository(name, config);
        if (digest is null)
        {
            logger.LogWarning("Published '{Name}', but couldn't read its digest; it is deployed by tag {Repository}:{Tag}.",
                name, repository, tag);
            return null;
        }

        config.PublishedImages.Record(repository, tag, digest, Time.GetUtcNow());
        logger.LogInformation("'{Name}' is {Repository}@{Digest}.", name, repository, digest);
        return digest;
    }

    private async Task<BuiltImage> BuildDockerfileAsync(string name, DockerfileBuild build, DockerfileBuildInputs inputs,
        EnvironmentConfig config, ContainerRuntime runtime, CancellationToken ct)
    {
        var tool = runtime == ContainerRuntime.Podman ? "podman" : "docker";
        var tag = ServiceImage.Tag(name, config);
        var repository = ServiceImage.Repository(name, config);
        var reference = ImageReference.Format(repository, tag);

        logger.LogInformation("Building '{Name}' → {Reference} from {Dockerfile} ({Tool})...",
            name, reference, build.Dockerfile, tool);
        var environment = new Dictionary<string, string?>(inputs.Environment, StringComparer.Ordinal);
        if (runtime == ContainerRuntime.Docker && inputs.Secrets.Count > 0)
        {
            // Build secrets need BuildKit, which DOCKER_BUILDKIT=0 turns off.
            environment["DOCKER_BUILDKIT"] = "1";
        }

        (await Runner.RunAsync(new ProcessSpec(tool,
                DockerfileBuildCommands.BuildArgs(build, reference, config.ContainerOs, config.ContainerArch, inputs))
            {
                Log = logger,
                Env = environment.Count > 0 ? environment : null
            }, ct))
            .EnsureSuccess($"{tool} build");

        if (string.IsNullOrEmpty(config.ContainerRegistry))
        {
            logger.LogInformation("No container registry configured: '{Name}' stays a local image.", name);
            return new BuiltImage(name, repository, tag, Pushed: false, Digest: null);
        }

        if (runtime == ContainerRuntime.Podman)
        {
            // podman push prints no digest; it writes one to a file on request.
            var digestFile = Path.Combine(Path.GetTempPath(), $"deployify-{Guid.NewGuid():N}.digest");
            try
            {
                (await Runner.RunAsync(new ProcessSpec(tool, ["push", "--digestfile", digestFile, reference]) { Log = logger }, ct))
                    .EnsureSuccess("podman push");
                return new BuiltImage(name, repository, tag, Pushed: true, RecordDigest(config, name, tag,
                    File.Exists(digestFile) ? (await File.ReadAllTextAsync(digestFile, ct)).Trim() : null));
            }
            finally
            {
                File.Delete(digestFile);
            }
        }
        else
        {
            var push = (await Runner.RunAsync(new ProcessSpec(tool, ["push", reference]) { Log = logger }, ct))
                .EnsureSuccess("docker push");
            return new BuiltImage(name, repository, tag, Pushed: true, RecordDigest(config, name, tag, ReadPushDigest(push.Stdout)));
        }
    }

    [GeneratedRegex("\"GeneratedContainerDigest\"\\s*:\\s*\"(sha256:[0-9a-f]{64})\"")]
    private static partial Regex SdkDigestPattern();

    [GeneratedRegex("digest: (sha256:[0-9a-f]{64})")]
    private static partial Regex PushDigestPattern();

    /// <summary>
    /// The <c>dotnet publish</c> arguments, one list item per argument, so a project path with
    /// spaces or a repository with unusual characters can't split into extra arguments.
    /// </summary>
    internal static IReadOnlyList<string> BuildPublishArgs(
        string projectPath, string os, string arch, string repository, string tag, params string[] properties)
        =>
        [
            "publish", projectPath, "-t:PublishContainer", "--os", os, "--arch", arch,
            $"-p:ContainerRepository={repository}", $"-p:ContainerImageTag={tag}",
            .. properties.Select(p => p.Trim()).Where(p => p.Length > 0)
        ];

    /// <summary>
    /// Returns the explicit ContainerDaemonSocket MSBuild property for the active runtime,
    /// or an empty string when the default socket location is used.
    /// Passing this explicitly prevents the "pipe has been ended" IOException that occurs
    /// when Microsoft.NET.Build.Containers probes for the socket and fails silently.
    /// </summary>
    private static string GetContainerDaemonSocketArg(ContainerRuntime runtime)
    {
        if (runtime == ContainerRuntime.Podman)
        {
            // Find the Podman socket and pass it explicitly
            foreach (var path in PodmanSocketCandidates())
            {
                if (File.Exists(path))
                {
                    return $" -p:ContainerDaemonSocket=unix://{path}";
                }
            }

            // Fall back to DOCKER_HOST if set
            var dockerHost = Environment.GetEnvironmentVariable("DOCKER_HOST");
            if (!string.IsNullOrEmpty(dockerHost))
            {
                return $" -p:ContainerDaemonSocket={dockerHost}";
            }
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // On Windows, Docker Desktop uses a named pipe.
            // Microsoft.NET.Build.Containers expects the npipe URI format.
            return " -p:ContainerDaemonSocket=npipe:////./pipe/docker_engine";
        }
        else
        {
            // On Linux/macOS use the Unix socket
            var sock = Environment.GetEnvironmentVariable("DOCKER_HOST");
            if (!string.IsNullOrEmpty(sock))
            {
                return $" -p:ContainerDaemonSocket={sock}";
            }

            var defaultSock = "/var/run/docker.sock";
            if (File.Exists(defaultSock))
            {
                return $" -p:ContainerDaemonSocket=unix://{defaultSock}";
            }
        }

        return string.Empty;
    }

    private async Task<bool> IsRuntimeReachableAsync(ContainerRuntime runtime, CancellationToken ct)
        => runtime == ContainerRuntime.Podman
            ? await IsPodmanReachableAsync(ct)
            : await IsDockerReachableAsync(ct);

    /// <summary>
    /// Resolves which container runtime to actually use.
    /// When set to Docker (the default), probes for Docker first, then falls back to Podman.
    /// </summary>
    private async Task<ContainerRuntime> ResolveRuntimeAsync(ContainerRuntime configured, CancellationToken ct)
    {
        if (configured == ContainerRuntime.Podman)
        {
            return ContainerRuntime.Podman;
        }

        if (await IsDockerReachableAsync(ct))
        {
            return ContainerRuntime.Docker;
        }

        if (await IsPodmanReachableAsync(ct))
        {
            logger.LogWarning(
                "Docker is not reachable. Podman was found on PATH — switching to Podman automatically. " +
                "Set containerRuntime: Podman in your environment config to silence this warning.");
            return ContainerRuntime.Podman;
        }

        logger.LogWarning(
            "Neither Docker nor Podman appear to be running. " +
            "The publish step may fail. Ensure a container runtime is available.");
        return ContainerRuntime.Docker;
    }

    /// <summary>
    /// Resolves a resource path from the Aspire manifest to an absolute path.
    /// Aspire emits resource paths relative to the solution/repo root. We walk up from
    /// the AppHost directory until we find an ancestor where the path resolves to a file.
    /// </summary>
    private string ResolveProjectPath(string appHostDirectory, string resourcePath)
    {
        // Aspire emits resource paths relative to the AppHost project directory.
        // Path.GetFullPath correctly resolves ../ segments.
        var normalized = resourcePath.Replace('/', Path.DirectorySeparatorChar)
                                     .Replace('\\', Path.DirectorySeparatorChar);

        var resolved = Path.GetFullPath(Path.Combine(appHostDirectory, normalized));
        if (File.Exists(resolved))
        {
            logger.LogInformation("Resolved '{Resource}' → {Path}", resourcePath, resolved);
            return resolved;
        }

        // Aspire sometimes generates one extra ../ depending on how dotnet run was invoked.
        // If the direct resolution doesn't exist, strip the leading ..\ and try again.
        var stripped = StripLeadingParent(normalized);
        if (stripped != normalized)
        {
            var viaStripped = Path.GetFullPath(Path.Combine(appHostDirectory, stripped));
            if (File.Exists(viaStripped))
            {
                logger.LogInformation("Resolved '{Resource}' → {Path} (stripped extra ../)", resourcePath, viaStripped);
                return viaStripped;
            }
        }

        logger.LogWarning(
            "Could not resolve '{ResourcePath}' from '{AppHostDir}'. Falling back to: {Fallback}",
            resourcePath, appHostDirectory, resolved);
        return resolved;
    }

    /// <summary>Removes the first ..\ or ../ segment from a normalized path.</summary>
    private static string StripLeadingParent(string path)
    {
        var parent = ".." + Path.DirectorySeparatorChar;
        return path.StartsWith(parent, StringComparison.Ordinal)
            ? path.Substring(parent.Length)
            : path;
    }

    private async Task<bool> IsDockerReachableAsync(CancellationToken ct)
    {
        return await Runner.IsAvailableAsync("docker", ["info"], TimeSpan.FromSeconds(3), ct);
    }

    private async Task<bool> IsPodmanReachableAsync(CancellationToken ct)
    {
        TrySetPodmanSocketAsDockerHost();
        return await Runner.IsAvailableAsync("podman", ["info"], TimeSpan.FromSeconds(3), ct);
    }

    private static void TrySetPodmanSocketAsDockerHost()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOCKER_HOST")))
        {
            return;
        }

        foreach (var path in PodmanSocketCandidates())
        {
            if (File.Exists(path))
            {
                Environment.SetEnvironmentVariable("DOCKER_HOST", $"unix://{path}");
                return;
            }
        }
    }

    private static IEnumerable<string> PodmanSocketCandidates()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var uid = GetUid();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (uid.HasValue)
            {
                yield return $"/run/user/{uid}/podman/podman.sock";
            }

            yield return Path.Combine(home, ".local/share/containers/podman/machine/podman.sock");
            yield return "/run/podman/podman.sock";
            yield return "/var/run/podman/podman.sock";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            yield return Path.Combine(home, ".local/share/containers/podman/machine/qemu/podman.sock");
            yield return Path.Combine(home, ".local/share/containers/podman/machine/podman.sock");
        }
    }

    /// <summary>
    /// The current user id, read straight from libc rather than by running <c>id -u</c>,
    /// so finding the rootless Podman socket needs no blocking child process.
    /// </summary>
    private static int? GetUid()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) &&
            !RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return null;
        }

        try
        {
            return (int)NativeMethods.getuid();
        }
        catch
        {
            return null;
        }
    }

    private static class NativeMethods
    {
        [DllImport("libc")]
        internal static extern uint getuid();
    }
}
