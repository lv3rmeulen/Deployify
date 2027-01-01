using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Deployify.ControlPlane.Options;
using Deployify.MultiControlPlane.Options;

namespace Deployify.MultiControlPlane.Applications;

/// <summary>What the dialog shows for one environment.</summary>
public sealed class EnvironmentForm(string name, string target)
{
    public string Name { get; } = name;

    public string Target { get; } = target;

    /// <summary>Empty for none.</summary>
    public string Column { get; set; } = "";

    /// <summary>Empty for none.</summary>
    public string PromoteFrom { get; set; } = "";

    public string Deployers { get; set; } = "";

    public string Approvers { get; set; } = "";

    public int RequiredApprovals { get; set; } = 1;

    public bool RequireSignature { get; set; }
}

/// <summary>An application as the dialog edits it, and the settings that makes.</summary>
public sealed partial class ApplicationForm
{
    private readonly ApplicationOptions _original;
    private readonly IReadOnlyList<string> _columns;

    /// <param name="original">The application to change; null for a new one.</param>
    public ApplicationForm(IReadOnlyList<string> columns, string? id = null, ApplicationOptions? original = null)
    {
        _columns = columns;
        _original = original ?? new ApplicationOptions();
        IsNew = original is null;
        Id = id ?? "";
        Name = _original.Name ?? "";
        Repository = _original.Repository ?? "";
        Directory = _original.WorkingDirectory;
        Viewers = Join(_original.Viewers);
    }

    public bool IsNew { get; }

    public string Directory { get; set; }

    public string Name { get; set; }

    public string Id { get; set; }

    public string Repository { get; set; }

    public string Viewers { get; set; }

    public IReadOnlyList<EnvironmentForm> Environments { get; private set; } = [];

    /// <summary>
    /// Fills in what the folder tells: its environments, and a name and ID for a new application. What
    /// was typed already stays.
    /// </summary>
    public void Found(IReadOnlyList<FoundEnvironment> environments)
    {
        if (IsNew)
        {
            var folder = Path.GetFileName(Directory.Trim().TrimEnd('/', '\\').Replace('\\', '/'));
            var name = AppHostSuffix().Replace(folder, "");
            Name = Name.Trim().Length > 0 ? Name : name;
            Id = Id.Trim().Length > 0 ? Id : NotInId().Replace(Name.ToLowerInvariant(), "-").Trim('-');
        }

        Environments = [.. environments.Select(e => Environments.FirstOrDefault(x => x.Name == e.Name && x.Target == e.Target) ?? Rules(e, environments))];
    }

    private EnvironmentForm Rules(FoundEnvironment environment, IReadOnlyList<FoundEnvironment> all)
    {
        var form = new EnvironmentForm(environment.Name, environment.Target) { Column = ColumnOf(environment.Name) };
        if (_original.Environments.TryGetValue(environment.Name, out var policy))
        {
            form.PromoteFrom = policy.PromoteFrom ?? "";
            form.Deployers = Join(policy.Deployers);
            form.Approvers = Join(policy.Approvers);
            form.RequireSignature = policy.RequireSignature;
            // Without anyone in it, 0 only says "no rules" (see Build): don't offer it as one.
            form.RequiredApprovals = policy.Deployers.Count + policy.Approvers.Count == 0 ? 1 : policy.RequiredApprovals;
        }
        else if (IsNew)
        {
            // Most are promoted from the environment in the column before.
            var index = Index(form.Column);
            form.PromoteFrom = all.Where(e => Index(ColumnOf(e.Name)) is var i && i >= 0 && i < index)
                .OrderByDescending(e => Index(ColumnOf(e.Name))).FirstOrDefault()?.Name ?? "";
        }

        return form;
    }

    private string ColumnOf(string environment)
        => _original.Columns.GetValueOrDefault(environment) is { } mapped
            ? _columns.FirstOrDefault(c => Same(c, mapped)) ?? mapped
            : _columns.FirstOrDefault(c => Same(c, environment)) ?? "";

    private int Index(string column) => _columns.ToList().FindIndex(c => Same(c, column));

    /// <summary>
    /// The settings. What the dialog doesn't show (the CLI, environment variables, rules of environments
    /// that aren't in the folder now) is kept from the original.
    /// </summary>
    public ApplicationOptions Build()
    {
        var app = ApplicationsFile.Copy(_original);
        app.WorkingDirectory = Directory.Trim();
        app.Name = NullIfEmpty(Name);
        app.Repository = NullIfEmpty(Repository);
        app.Viewers = Split(Viewers);
        foreach (var e in Environments)
        {
            app.Columns.Remove(e.Name);
            if (e.Column.Length > 0 && !Same(e.Column, e.Name))
            {
                app.Columns[e.Name] = e.Column;
            }

            app.Environments.Remove(e.Name);
            var (deployers, approvers) = (Split(e.Deployers), Split(e.Approvers));
            var empty = deployers.Count + approvers.Count == 0;
            if (!empty || e.PromoteFrom.Length > 0)
            {
                app.Environments[e.Name] = new EnvironmentPolicy
                {
                    PromoteFrom = NullIfEmpty(e.PromoteFrom),
                    Deployers = deployers,
                    Approvers = approvers,
                    // Nobody can make a request then. The rule is only there for the order.
                    RequiredApprovals = empty ? 0 : e.RequiredApprovals,
                    RequireSignature = e.RequireSignature
                };
            }
        }

        return app;
    }

    private static string Join(IEnumerable<string> entries) => string.Join(", ", entries);

    private static List<string> Split(string entries)
        => [.. entries.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)];

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"[.\-_ ]?AppHost$", RegexOptions.IgnoreCase)]
    private static partial Regex AppHostSuffix();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInId();
}
