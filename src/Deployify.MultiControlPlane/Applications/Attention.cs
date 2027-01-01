using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.ControlPlane.Components.Shared;
using Deployify.ControlPlane.State;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>Why something is on the "Needs attention" list, in the order the list has them.</summary>
public enum AttentionKind
{
    /// <summary>An application or environment whose state can't be read.</summary>
    Problem,

    /// <summary>A request that waits for approval.</summary>
    Approval,

    /// <summary>An environment whose last release failed or was rolled back.</summary>
    Failed,

    /// <summary>Something changed outside Deployify.</summary>
    Drift
}

/// <param name="Href">The page that deals with it, relative to the app's root.</param>
public sealed record AttentionItem(AttentionKind Kind, string ApplicationId, string Application, string Text, string Detail, string Href)
{
    /// <summary>For an approval: the request it is about.</summary>
    public RequestSummary? Request { get; init; }
}

/// <summary>What someone should look at, across applications.</summary>
public static class Attention
{
    public static IReadOnlyList<AttentionItem> For(IEnumerable<ApplicationRuntime> applications, DateTimeOffset now)
        => [.. applications
            .SelectMany(a => For(a.Id, a.Name, a.Snapshot, now))
            .OrderBy(i => i.Kind)];

    public static IEnumerable<AttentionItem> For(string id, string name, ControlPlaneSnapshot snapshot, DateTimeOffset now)
    {
        var page = Links.Application(id);
        if (snapshot.Error is { } error)
        {
            yield return new AttentionItem(AttentionKind.Problem, id, name, "Its environments can't be read", error, page);
        }

        foreach (var request in snapshot.OpenRequests.Where(r => r.Status == "Pending"))
        {
            yield return new AttentionItem(AttentionKind.Approval, id, name, request.Title,
                $"Requested by {request.RequestedBy} {Format.Ago(request.RequestedAt, now)}, {request.Approvals} of {request.RequiredApprovals} approvals",
                Links.Request(id, request.Environment, request.Id)) { Request = request };
        }

        foreach (var e in snapshot.Environments)
        {
            if (e.Error is not null)
            {
                yield return new AttentionItem(AttentionKind.Problem, id, name, $"The state of {e.Name} can't be read", e.Error, page);
                continue;
            }

            if (e.LastRelease is { } last && last.Outcome != "Succeeded")
            {
                var version = last.Version ?? Format.Short(last.Tag);
                var what = $"{Format.Words(last.Kind)}{(version.Length == 0 ? "" : $" of {version}")} to {e.Name}";
                yield return new AttentionItem(AttentionKind.Failed, id, name,
                    $"{what} {(last.Outcome == "RolledBack" ? "was rolled back" : "failed")}",
                    $"{Format.Ago(last.At, now)}{(last.Actor is null ? "" : $" by {last.Actor}")}{(e.Deployed is { } d ? $", {e.Name} runs {d.Label}" : "")}",
                    page + "#history");
            }

            if (e.Drift is { Status: "Drifted" } drift)
            {
                var since = (drift.Since ?? drift.CheckedAt) is { } at ? $"Since {Format.Ago(at, now)}" : "";
                var services = drift.Entries.GroupBy(x => x.Service).ToList();
                if (services.Count == 0)
                {
                    yield return new AttentionItem(AttentionKind.Drift, id, name, $"{e.Name} was changed outside Deployify", since, page + "#environments");
                }

                foreach (var service in services)
                {
                    yield return new AttentionItem(AttentionKind.Drift, id, name,
                        $"{service.Key} in {e.Name}: {Describe(service.First())}{(service.Count() > 1 ? $" (and {service.Count() - 1} more)" : "")}",
                        since, page + "#environments");
                }
            }
        }
    }

    public static string Describe(DriftEntryView entry) => entry.Kind switch
    {
        "Missing" => "deployed, but no longer on the target",
        "Extra" => "on the target, but not part of what was deployed",
        "Changed" when entry.Field is not null => $"{entry.Field}: {entry.Deployed ?? "(none)"} deployed, {entry.Live ?? "(none)"} live",
        "Changed" => "its settings differ from what was deployed",
        _ => "couldn't be compared"
    };

    /// <summary>"2 approvals, 1 failed release, 2 drift alerts".</summary>
    public static string Summary(IReadOnlyList<AttentionItem> items)
    {
        string? Count(AttentionKind kind, string one, string many)
            => items.Count(i => i.Kind == kind) is var n && n == 0 ? null : $"{n} {(n == 1 ? one : many)}";

        return string.Join(", ", new[]
        {
            Count(AttentionKind.Problem, "problem", "problems"),
            Count(AttentionKind.Approval, "approval", "approvals"),
            Count(AttentionKind.Failed, "failed release", "failed releases"),
            Count(AttentionKind.Drift, "drift alert", "drift alerts")
        }.OfType<string>());
    }
}

/// <summary>Addresses of the app's pages, relative to its root.</summary>
public static class Links
{
    public static string Application(string id) => $"apps/{Uri.EscapeDataString(id)}";

    public static string Request(string id, string environment, string request)
        => $"{Application(id)}/requests/{Uri.EscapeDataString(environment)}/{Uri.EscapeDataString(request)}";

    public static string NewRequest(string id, string? kind = null, string? to = null)
        => $"{Application(id)}/new-request" + (kind is null ? "" : $"?kind={kind}&to={Uri.EscapeDataString(to ?? "")}");

    public static string History(string? id = null, string? environment = null)
        => "history" + (id is null ? "" : $"?app={Uri.EscapeDataString(id)}" + (environment is null ? "" : $"&env={Uri.EscapeDataString(environment)}"));
}
