using System;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Processes;
using Deployify.Core.Services;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Fly;

/// <summary>
/// Copies the images Deployify built into Fly's registry (<c>registry.fly.io/{app}</c>), which is
/// where Fly pulls private images from: it can't pull them from other registries. The copy keeps
/// the digest, so the app runs exactly what <c>publish</c> pushed. It uses crane, skopeo or docker
/// buildx, signed in to registry.fly.io with the API token the way <c>fly auth docker</c> does.
/// </summary>
internal sealed class FlyImages(IProcessRunner runner, string token, ILogger logger)
{
    private readonly ImageCopier _copier = new(runner, logger);
    private ImageCopyTool? _tool;

    public async Task CopyAsync(ImageCopy copy, CancellationToken ct)
    {
        var tool = await SignInAsync(ct);
        if (copy.Digest is { } digest)
        {
            if (await _copier.ExistsAsync(tool, copy.TargetRepository, digest, ct))
            {
                return;
            }

            await _copier.CopyAsync(tool, copy.SourceRepository, digest, copy.TargetRepository, copy.Tag, ct);
            logger.LogInformation("Copied {Source}@{Digest} to {Target}:{Tag}.", copy.SourceRepository, digest, copy.TargetRepository, copy.Tag);
            return;
        }

        logger.LogWarning("{Source}:{Tag} has no recorded digest (publish didn't push it), so its tag is copied as it is now.",
            copy.SourceRepository, copy.Tag);
        await _copier.CopyTagAsync(tool, copy.SourceRepository, copy.Tag, copy.TargetRepository, ct);
    }

    /// <summary>Finds a copy tool and signs it in to registry.fly.io, once.</summary>
    private async Task<ImageCopyTool> SignInAsync(CancellationToken ct)
    {
        if (_tool is { } tool)
        {
            return tool;
        }

        tool = await _copier.DetectAsync(ct) ?? throw new InvalidOperationException(
            "Copying images into registry.fly.io needs crane, skopeo or docker (with buildx) on PATH. Install one, or set " +
            "TargetConfig.fly.Images to \"Direct\" if Fly can pull your images from ContainerRegistry (public images only).");

        var spec = tool switch
        {
            ImageCopyTool.Crane => new ProcessSpec("crane", ["auth", "login", FlyNames.Registry, "-u", "x", "--password-stdin"]),
            ImageCopyTool.Skopeo => new ProcessSpec("skopeo", ["login", "--username", "x", "--password-stdin", FlyNames.Registry]),
            _ => new ProcessSpec("docker", ["login", FlyNames.Registry, "-u", "x", "--password-stdin"])
        };
        var result = await runner.RunAsync(spec with { Stdin = FlyApi.BareToken(token), Sensitive = true, Timeout = TimeSpan.FromMinutes(1) }, ct);
        if (!result.Ok)
        {
            throw new InvalidOperationException(
                $"{spec.FileName} couldn't sign in to {FlyNames.Registry} with the API token: {result.ErrorOrOutput.Trim()}");
        }

        _tool = tool;
        return tool;
    }
}
