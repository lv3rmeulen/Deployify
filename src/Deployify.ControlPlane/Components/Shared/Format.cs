using System;
using System.Globalization;

namespace Deployify.ControlPlane.Components.Shared;

/// <summary>How times, commits and states read on the pages.</summary>
public static class Format
{
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t || t == DateTimeOffset.MinValue)
        {
            return "";
        }

        var span = now - t;
        return span switch
        {
            { TotalSeconds: < 0 } => When(t),
            { TotalSeconds: < 60 } => "just now",
            { TotalMinutes: < 60 } => $"{(int)span.TotalMinutes} min ago",
            { TotalHours: < 24 } => $"{(int)span.TotalHours} h ago",
            { TotalDays: < 7 } => $"{(int)span.TotalDays} d ago",
            _ => When(t)
        };
    }

    public static string When(DateTimeOffset? at)
        => at is { } t ? t.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.InvariantCulture) : "";

    /// <summary>"in 13 min", "expired".</summary>
    public static string Until(DateTimeOffset at, DateTimeOffset now)
    {
        var span = at - now;
        return span <= TimeSpan.Zero ? "expired"
            : span.TotalMinutes < 1 ? "in under a minute"
            : span.TotalHours < 1 ? $"in {(int)span.TotalMinutes} min"
            : $"in {(int)span.TotalHours} h";
    }

    public static string Short(string? sha) => sha is { Length: > 12 } s ? s[..12] : sha ?? "";

    /// <summary>sha256:9c1e…41ab</summary>
    public static string Digest(string? digest)
        => digest is { Length: > 20 } d && d.StartsWith("sha256:", StringComparison.Ordinal) ? $"{d[..11]}…{d[^4..]}" : digest ?? "by tag";

    public static string Badge(string? status) => status switch
    {
        "Succeeded" or "InSync" or "Matches" => "badge ok",
        "Pending" or "Queued" or "Drifted" or "RolledBack" or "Unknown" => "badge warn",
        "Failed" or "Rejected" or "Error" => "badge bad",
        "Running" => "badge info",
        _ => "badge"
    };

    /// <summary>"InSync" → "In sync", "RolledBack" → "Rolled back".</summary>
    public static string Words(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var text = new System.Text.StringBuilder();
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (i > 0 && char.IsUpper(c))
            {
                text.Append(' ').Append(char.ToLowerInvariant(c));
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }
}
