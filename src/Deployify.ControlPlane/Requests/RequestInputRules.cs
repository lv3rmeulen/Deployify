using System.Text.RegularExpressions;

namespace Deployify.ControlPlane.Requests;

/// <summary>
/// What a request's free-text fields may hold. They become CLI arguments, so a value that the CLI
/// could read as an option (<c>--auto-approve</c>, say) must never get through.
/// </summary>
public static partial class RequestInputRules
{
    /// <summary>Why <paramref name="tag"/> isn't an image tag, or null when it is one.</summary>
    /// <remarks>The OCI distribution spec's tag: a letter, digit or <c>_</c>, then up to 127 of those, <c>.</c> and <c>-</c>.</remarks>
    public static string? WhyNotImageTag(string tag)
        => ImageTag().IsMatch(tag)
            ? null
            : $"'{tag}' isn't an image tag: use up to 128 letters, digits, '_', '.' and '-', starting with a letter, digit or '_'.";

    /// <summary>Why <paramref name="id"/> isn't a rollout ID, or null when it is one.</summary>
    /// <remarks>Rollout IDs start with their UTC start time, <c>yyyyMMdd-HHmmss-</c>, then the environment, as 'deployify status' lists them.</remarks>
    public static string? WhyNotRolloutId(string id)
        => RolloutId().IsMatch(id)
            ? null
            : $"'{id}' isn't a rollout ID: they look like 20261204-101500-prod, as 'deployify status' lists them.";

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$")]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}-[^\s\p{C}]{1,200}$")]
    private static partial Regex RolloutId();
}
