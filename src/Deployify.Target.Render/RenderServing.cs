using System.Collections.Generic;
using System.Linq;

namespace Deployify.Target.Render;

/// <summary>
/// What a service runs, read from its deploys. Its settings don't say that: Render saves them
/// before a deploy starts, and neither a failed deploy nor a rollback puts them back.
/// </summary>
internal static class RenderServing
{
    /// <summary>How many of a service's latest deploys to read.</summary>
    public const int DeploysToRead = 20;

    /// <summary>
    /// Why the service doesn't run its saved settings, or null when it does: nothing is live, the
    /// newest deploy isn't the live one, or the live one is a rollback.
    /// </summary>
    /// <param name="deploys">The service's latest deploys, newest first.</param>
    public static string? Outdated(IReadOnlyList<RenderDeploy> deploys)
    {
        if (deploys.Count == 0)
        {
            return "never deployed";
        }

        var newest = deploys[0];
        if (deploys.FirstOrDefault(d => d.IsLive) is not { } live)
        {
            return $"nothing is live, {newest.Id} is {newest.Status}";
        }

        return live.Trigger == "rollback" ? $"{live.Id} is a rollback"
            : live.Id != newest.Id ? $"{live.Id} is live, {newest.Id} is {newest.Status}"
            : null;
    }

    /// <summary>The image of the live deploy, or <paramref name="saved"/>, the one in the service's settings, when that isn't known.</summary>
    public static string? Image(IReadOnlyList<RenderDeploy> deploys, string? saved)
        => deploys.FirstOrDefault(d => d.IsLive)?.ImageRef is { Length: > 0 } image ? RenderNames.ImagePath(image, null) : saved;
}
