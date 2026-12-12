using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.Core.Models;

namespace Deployify.Core.Rollouts;

/// <summary>
/// Which built images a rollback would bring back, worked out from the release history, so
/// <c>rollback --require-signature</c> can check their signatures before restoring anything.
/// </summary>
/// <remarks>
/// A rollout's journal records the target's revisions, not images. The images that ran before
/// rollout R are those of the last deploy that took effect before R's own deploy record: a
/// succeeded deploy, or, when that was a rollback of an earlier rollout X, what ran before X.
/// Deploys that were rolled back changed nothing and are skipped; one that failed partway leaves
/// the images unknown. Publishes and promotes don't change what runs.
/// </remarks>
public static class RollbackImages
{
    /// <summary>How many rollbacks of rollbacks are followed before giving up.</summary>
    private const int MaxDepth = 10;

    /// <summary>The images to verify, or why they can't be known.</summary>
    /// <param name="Images">Built images of the services being restored; services that aren't built images are left out.</param>
    public sealed record Result(IReadOnlyList<ReleaseImage> Images, string? Problem)
    {
        public static Result Fail(string problem) => new([], problem);
    }

    /// <param name="newestFirst">The environment's release records, newest first.</param>
    /// <param name="rolloutId">The rollout being undone.</param>
    /// <param name="services">The services the rollback restores to an earlier revision.</param>
    public static Result Find(IReadOnlyList<ReleaseRecord> newestFirst, string rolloutId, IReadOnlyCollection<string> services)
    {
        if (newestFirst.Count == 0)
        {
            return Result.Fail("the environment has no release history (State.History.Keep may be -1), so the images it would restore are unknown");
        }

        var deployOfRollout = DeployOf(newestFirst, rolloutId);
        if (deployOfRollout < 0)
        {
            return Result.Fail($"the release history no longer has the deploy of rollout {rolloutId}, so the images it would restore are unknown");
        }

        // Built at the time of the rollout: a restored service that isn't among them is no built image (redis, postgres…).
        var built = newestFirst[deployOfRollout].Images.Select(i => i.Service).ToHashSet(StringComparer.Ordinal);
        var wanted = services.Where(built.Contains).ToList();
        if (wanted.Count == 0)
        {
            return new Result([], null);
        }

        var before = Before(newestFirst, deployOfRollout + 1, 0);
        if (before.Problem is not null)
        {
            return before;
        }

        var images = new List<ReleaseImage>();
        foreach (var service in wanted)
        {
            if (before.Images.FirstOrDefault(i => i.Service == service) is not { } image)
            {
                return Result.Fail($"the deploy before rollout {rolloutId} has no image for {service}");
            }

            if (image.Digest is null)
            {
                return Result.Fail($"{service} ran {image.Repository}:{image.Tag} before rollout {rolloutId}, which isn't pinned by digest, so its signature can't be checked");
            }

            images.Add(image);
        }

        return new Result(images, null);
    }

    /// <summary>The images running after the records from <paramref name="start"/> on (newest first) took effect.</summary>
    private static Result Before(IReadOnlyList<ReleaseRecord> newestFirst, int start, int depth)
    {
        for (var i = start; i < newestFirst.Count; i++)
        {
            var record = newestFirst[i];
            switch (record.Kind, record.Outcome)
            {
                case (ReleaseKind.Deploy, ReleaseOutcome.Succeeded):
                    return new Result(record.Images, null);
                case (ReleaseKind.Deploy, ReleaseOutcome.RolledBack):
                    continue; // put back what ran before it
                case (ReleaseKind.Deploy, _):
                    return Result.Fail($"the deploy recorded at {record.At:u} failed partway, so it isn't known which images ran after it");
                case (ReleaseKind.Rollback, ReleaseOutcome.Succeeded) when record.RolloutId is { } undone:
                    if (depth >= MaxDepth)
                    {
                        return Result.Fail("too many rollbacks of rollbacks to follow in the release history");
                    }

                    var deploy = DeployOf(newestFirst, undone, from: i + 1);
                    if (deploy < 0)
                    {
                        return Result.Fail($"the release history no longer has the deploy of rollout {undone}, which a later rollback undid");
                    }

                    return Before(newestFirst, deploy + 1, depth + 1);
                case (ReleaseKind.Rollback, _):
                    return Result.Fail($"the rollback recorded at {record.At:u} didn't complete, so it isn't known which images ran after it");
                default:
                    continue; // publish, promote: nothing ran
            }
        }

        return Result.Fail("the release history has no earlier deploy, so the images it would restore are unknown");
    }

    private static int DeployOf(IReadOnlyList<ReleaseRecord> newestFirst, string rolloutId, int from = 0)
    {
        for (var i = from; i < newestFirst.Count; i++)
        {
            if (newestFirst[i] is { Kind: ReleaseKind.Deploy } r && r.RolloutId == rolloutId)
            {
                return i;
            }
        }

        return -1;
    }
}
