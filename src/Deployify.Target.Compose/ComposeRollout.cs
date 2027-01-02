using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Deployify.Core.Interfaces;

namespace Deployify.Target.Compose;

/// <summary>The parts of <c>docker inspect</c> on a Compose container the rollout needs.</summary>
public sealed record ComposeContainerStatus(
    string Id,
    string ImageId,
    string Status,
    string? Health,
    int RestartCount,
    int ExitCode,
    string? ConfigFiles,
    IReadOnlyList<string>? Env = null,
    IReadOnlyList<ComposeContainerMount>? Mounts = null,
    string? ConfigHash = null)
{
    /// <summary>Compose's hash of the service's configuration, which tells it whether to recreate the container.</summary>
    public const string ConfigHashLabel = "com.docker.compose.config-hash";

    public const string ConfigFilesLabel = "com.docker.compose.project.config_files";

    public static IReadOnlyList<ComposeContainerStatus> ParseInspect(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<ComposeContainerStatus>();
        foreach (var c in doc.RootElement.EnumerateArray())
        {
            var state = c.TryGetProperty("State", out var s) ? s : default;
            string? health = null;
            if (state.ValueKind == JsonValueKind.Object && state.TryGetProperty("Health", out var h) &&
                h.ValueKind == JsonValueKind.Object)
            {
                health = Str(h, "Status");
            }

            var mounts = new List<ComposeContainerMount>();
            if (c.TryGetProperty("Mounts", out var mountList) && mountList.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mountList.EnumerateArray())
                {
                    mounts.Add(new ComposeContainerMount(Str(m, "Type") ?? "", Str(m, "Name"), Str(m, "Source"), Str(m, "Destination") ?? ""));
                }
            }

            string? configFiles = null;
            string? configHash = null;
            List<string>? env = null;
            if (c.TryGetProperty("Config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
            {
                if (cfg.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
                {
                    configFiles = Str(labels, ConfigFilesLabel);
                    configHash = Str(labels, ConfigHashLabel);
                }

                if (cfg.TryGetProperty("Env", out var envArray) && envArray.ValueKind == JsonValueKind.Array)
                {
                    var id = Str(c, "Id") ?? "";
                    env = [.. envArray.EnumerateArray().Select(e => e.GetString()).OfType<string>().Where(e => !IsPodmans(e, id))];
                }
            }

            result.Add(new ComposeContainerStatus(
                Str(c, "Id") ?? "",
                WithAlgorithm(Str(c, "Image") ?? ""),
                Str(state, "Status") ?? "unknown",
                health,
                Int(c, "RestartCount"),
                Int(state, "ExitCode"),
                configFiles,
                env,
                mounts,
                configHash));
        }

        return result;
    }

    /// <summary>Podman gives an image's ID without the <c>sha256:</c> that Docker and Compose write before it.</summary>
    private static string WithAlgorithm(string id) => id.Length == 64 && !id.Contains(':') ? "sha256:" + id : id;

    /// <summary>
    /// Whether Podman added the variable itself: that this is a container, and the container's own short ID as its host name. A
    /// rollback must not give them to another container, nor see a changed environment in them.
    /// </summary>
    private static bool IsPodmans(string variable, string containerId)
        => variable == "container=podman" ||
           (containerId.Length > 12 && variable == "HOSTNAME=" + containerId[..12]);

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int Int(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32()
            : 0;
}

/// <summary>A mount of a container, from <c>docker inspect</c>: a volume (with its name) or a bind mount (with its source).</summary>
public sealed record ComposeContainerMount(string Type, string? Name, string? Source, string Destination);

/// <summary>
/// Health of a Compose service. A revision is the image ID (<c>sha256:…</c>) its containers run,
/// which, unlike a tag such as <c>latest</c>, can't move to another image.
/// </summary>
internal static class ComposeRolloutHealth
{
    public static HealthObservation Evaluate(IReadOnlyList<ComposeContainerStatus> containers, string imageId)
    {
        if (containers.Count == 0)
        {
            return HealthObservation.Progressing("waiting for the container to be created");
        }

        var ours = containers.Where(c => c.ImageId == imageId).ToList();
        if (ours.Count == 0)
        {
            return HealthObservation.Failed($"the service runs {Short(containers[0].ImageId)} instead of {Short(imageId)}");
        }

        if (ours.FirstOrDefault(c => c.Status is "exited" or "dead") is { } stopped)
        {
            return HealthObservation.Failed($"the container exited with code {stopped.ExitCode}");
        }

        if (ours.FirstOrDefault(c => c.RestartCount >= 2) is { } looping)
        {
            return HealthObservation.Failed(
                $"the container keeps restarting ({looping.RestartCount} restarts, last exit code {looping.ExitCode})");
        }

        if (ours.Any(c => c.Health == "unhealthy"))
        {
            return HealthObservation.Failed("the container's healthcheck is failing");
        }

        if (ours.FirstOrDefault(c => c.Status != "running") is { } notRunning)
        {
            return HealthObservation.Progressing($"the container is {notRunning.Status}");
        }

        if (ours.Any(c => c.Health == "starting"))
        {
            return HealthObservation.Progressing("waiting for the healthcheck");
        }

        if (containers.Any(c => c.ImageId != imageId && c.Status == "running"))
        {
            return HealthObservation.Progressing("an old container is still running");
        }

        var checkedHealth = ours.All(c => c.Health == "healthy");
        return HealthObservation.Healthy(
            $"{ours.Count} container(s) running" + (checkedHealth ? ", healthy" : " (no healthcheck)"));
    }

    /// <summary>
    /// An override file that pins one service to an image ID, never pulls it and, when
    /// <paramref name="environment"/> is given, replaces the service's environment with exactly those
    /// <c>NAME=value</c> entries (<c>!override</c> needs Docker Compose 2.24.4 or later). Values are
    /// escaped so Compose doesn't interpolate <c>$</c> in them.
    /// </summary>
    public static string PinImageOverride(string service, string imageId, IReadOnlyList<string>? environment = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Written by deployify while rolling back; not used by a normal apply.");
        sb.AppendLine("services:");
        sb.AppendLine($"  {Quote(service)}:");
        sb.AppendLine($"    image: {Quote(imageId)}");
        sb.AppendLine("    pull_policy: never");
        if (environment is not null)
        {
            sb.AppendLine("    environment: !override");
            foreach (var entry in environment)
            {
                var eq = entry.IndexOf('=');
                var (name, value) = eq < 0 ? (entry, "") : (entry[..eq], entry[(eq + 1)..]);
                sb.AppendLine($"      {Quote(name)}: {Quote(value.Replace("$", "$$"))}");
            }
        }

        return sb.ToString();
    }

    /// <summary>The first 12 hex digits of an image ID, for file names.</summary>
    public static string ShortHex(string imageId)
    {
        var hex = imageId.StartsWith("sha256:", StringComparison.Ordinal) ? imageId[7..] : imageId;
        return hex.Length > 12 ? hex[..12] : hex;
    }

    public static string Short(string imageId)
        => imageId.StartsWith("sha256:", StringComparison.Ordinal) && imageId.Length > 19 ? imageId[..19] : imageId;

    /// <summary>A YAML double-quoted scalar (JSON string syntax is valid YAML).</summary>
    private static string Quote(string value) => JsonSerializer.Serialize(value);
}
