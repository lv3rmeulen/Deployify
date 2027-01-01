using System;
using System.Collections.Generic;
using System.Linq;
using Deployify.ControlPlane.Components.Shared;
using Deployify.ControlPlane.State;
using Deployify.MultiControlPlane.Options;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>What the main screen shows for one environment. <paramref name="Css"/> is <c>""</c>, <c>info</c>, <c>warn</c> or <c>bad</c>.</summary>
public sealed record EnvironmentCell(string Environment, string Version, string Status, string Css);

/// <summary>An application's row of environments: one per column (null where it has none), and those without a column.</summary>
public sealed record EnvironmentRow(IReadOnlyList<EnvironmentCell?> Columns, IReadOnlyList<EnvironmentCell> Others);

public static class EnvironmentCells
{
    /// <summary>
    /// Puts each environment in the column <see cref="ApplicationOptions.Columns"/> gives it, or else
    /// the one with its name. One given a column goes before one that only has its name.
    /// </summary>
    public static EnvironmentRow Row(ControlPlaneSnapshot snapshot, IReadOnlyList<string> columns, IReadOnlyDictionary<string, string> mapped)
    {
        var cells = new EnvironmentCell?[columns.Count];
        var others = new List<EnvironmentCell>();
        foreach (var environment in snapshot.Environments.OrderBy(e => mapped.ContainsKey(e.Name) ? 0 : 1).ThenBy(e => e.Order))
        {
            var name = mapped.GetValueOrDefault(environment.Name, environment.Name);
            var index = columns.ToList().FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
            var cell = Cell(environment, snapshot.OpenRequests);
            if (index >= 0 && cells[index] is null)
            {
                cells[index] = cell;
            }
            else
            {
                others.Add(cell);
            }
        }

        return new EnvironmentRow(cells, others);
    }

    /// <summary>The version, and the one thing about the environment that matters most right now.</summary>
    public static EnvironmentCell Cell(EnvironmentView e, IReadOnlyList<RequestSummary> openRequests)
    {
        var (status, css) = Status(e, openRequests.FirstOrDefault(r => string.Equals(r.Environment, e.Name, StringComparison.OrdinalIgnoreCase)));
        return new EnvironmentCell(e.Name, e.Deployed?.Label ?? "–", status, css);
    }

    private static (string Status, string Css) Status(EnvironmentView e, RequestSummary? request)
    {
        if (e.Error is not null)
        {
            return ("Can't read state", "bad");
        }

        if (e.Lock is { } held)
        {
            return ($"Locked: {held.Operation}", "info");
        }

        if (e.LastRelease is { } last && last.Outcome != "Succeeded")
        {
            return ($"{Format.Words(last.Kind)} {(last.Outcome == "RolledBack" ? "rolled back" : "failed")}", "bad");
        }

        return (e.Drift?.Status, request?.Status) switch
        {
            ("Drifted", _) => ("Drift", "warn"),
            (_, "Pending") => ("Needs approval", "info"),
            (_, "Queued" or "Running") => ("Deploying", "info"),
            ("Error" or "Unknown", _) => ("Drift unknown", "warn"),
            _ when e.Deployed is null => ("Not deployed", ""),
            ("InSync", _) => ("In sync", ""),
            // Nobody checks it for drift, so don't claim it's in sync.
            _ => ("Deployed", "")
        };
    }
}
