using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Deployify.ControlPlane.Options;

namespace Deployify.MultiControlPlane.Options;

/// <summary>The <c>MultiControlPlane</c> section of the configuration.</summary>
public sealed partial class MultiControlPlaneOptions
{
    public const string Section = "MultiControlPlane";

    /// <summary>The columns used when <see cref="Columns"/> is empty.</summary>
    public static IReadOnlyList<string> DefaultColumns { get; } = ["dev", "staging", "prod"];

    /// <summary>
    /// The applications, keyed by the ID their pages are at (<c>/apps/{id}</c>). Administrators can add
    /// more on the pages; those are kept in <see cref="ApplicationsFile"/>.
    /// </summary>
    public Dictionary<string, ApplicationOptions> Applications { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Who may add, change and remove applications on the pages: <c>user:&lt;id&gt;</c> or
    /// <c>role:&lt;name&gt;</c> entries (no <c>*</c>). They see every application. Empty: nobody.
    /// </summary>
    /// <remarks>
    /// An administrator decides who approves deploys and which folder the CLI runs in, so this is as
    /// good as access to every target.
    /// </remarks>
    public List<string> Administrators { get; set; } = [];

    /// <summary>Where applications added on the pages are kept. A relative path is relative to the app.</summary>
    public string ApplicationsFile { get; set; } = "applications.json";

    /// <summary>
    /// The environment columns of the main screen, in promotion order. Empty: dev, staging and prod.
    /// An environment goes in the column with its name, or the one <see cref="ApplicationOptions.Columns"/> gives it.
    /// </summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>The program that runs the Deployify CLI, for applications that don't set their own.</summary>
    public string Cli { get; set; } = "deployify";

    /// <summary>Arguments put before every command, for applications that don't set their own <see cref="ApplicationOptions.Cli"/>.</summary>
    public List<string> CliArgs { get; set; } = [];

    /// <summary>The app's own address, for the links in release records. Without it, the address a request was made from.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Where the pages connect to the SignalR hub from the server, when that differs from the browser's address.</summary>
    public string? HubUrl { get; set; }

    /// <summary>How often each application's deployment state is read.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often to run <c>deployify drift --all --no-notify</c> for each application. Off when not set.</summary>
    public TimeSpan? DriftCheckInterval { get; set; }

    /// <summary>How long one CLI command of a run may take before it is stopped.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>How many release records per environment are read.</summary>
    public int HistoryLimit { get; set; } = 50;

    /// <summary>
    /// Who may see an application that has no <see cref="ApplicationOptions.Viewers"/> of its own:
    /// <c>user:&lt;id&gt;</c>, <c>role:&lt;name&gt;</c> or <c>*</c>. Both empty: everyone who can sign in.
    /// </summary>
    public List<string> Viewers { get; set; } = [];

    public ControlPlaneAuthOptions Auth { get; set; } = new();

    /// <summary><see cref="Columns"/>, or <see cref="DefaultColumns"/> when it is empty.</summary>
    public IReadOnlyList<string> ColumnNames => Columns.Count > 0 ? Columns : DefaultColumns;

    /// <summary>The settings the single-application control plane's services run on for <paramref name="app"/>.</summary>
    public ControlPlaneOptions For(string id, ApplicationOptions app)
        => new()
        {
            WorkingDirectory = app.WorkingDirectory,
            Cli = app.Cli ?? Cli,
            CliArgs = app.Cli is null ? CliArgs : app.CliArgs,
            PublicUrl = string.IsNullOrWhiteSpace(PublicUrl) ? null : ApplicationUrl(PublicUrl, id),
            PollInterval = PollInterval,
            DriftCheckInterval = app.DriftCheckInterval ?? DriftCheckInterval,
            CommandTimeout = CommandTimeout,
            HistoryLimit = HistoryLimit,
            Environments = app.Environments,
            Viewers = app.Viewers.Count > 0 ? app.Viewers : Viewers,
            Auth = Auth
        };

    /// <summary>Where an application's pages are, below <paramref name="root"/>.</summary>
    public static string ApplicationUrl(string root, string id) => $"{root.TrimEnd('/')}/apps/{Uri.EscapeDataString(id)}";

    /// <summary>
    /// <paramref name="message"/> from a single-application service, with the setting names it
    /// mentions (<c>ControlPlane:Environments:prod</c>) changed to where they are here.
    /// </summary>
    public static string Localize(string message, string id)
        => SettingName().Replace(message, m => m.Groups[1].Value == "Auth"
            ? $"{Section}:Auth"
            : $"{Section}:Applications:{id}:{m.Groups[1].Value}");

    /// <summary>What is wrong with the settings; empty when nothing is. Checked at startup.</summary>
    public IEnumerable<string> Validate()
    {
        foreach (var column in ColumnNames.GroupBy(c => c, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            yield return $"{Section}:Columns lists '{column.Key}' more than once.";
        }

        foreach (var problem in EnvironmentPolicy.CheckEntries(Viewers, allowEveryone: true))
        {
            yield return $"{Section}:Viewers: {problem}";
        }

        foreach (var problem in EnvironmentPolicy.CheckEntries(Administrators, allowEveryone: false))
        {
            yield return $"{Section}:Administrators: {problem.Replace("approvers must", "administrators must", StringComparison.Ordinal)}";
        }

        foreach (var problem in Applications.SelectMany(a => Validate(a.Key, a.Value)))
        {
            yield return problem;
        }
    }

    /// <summary>What is wrong with one application's settings.</summary>
    public IEnumerable<string> Validate(string id, ApplicationOptions app)
    {
        var at = $"{Section}:Applications:{id}";
        if (!ApplicationId().IsMatch(id))
        {
            yield return $"{at}: an application's ID is part of its address, so use up to 63 letters, digits and '-', starting with a letter or digit.";
        }

        if (string.IsNullOrWhiteSpace(app.WorkingDirectory))
        {
            yield return $"{at}:WorkingDirectory must name the AppHost directory that holds deployify-state.json.";
        }

        foreach (var (environment, column) in app.Columns)
        {
            if (!ColumnNames.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                yield return $"{at}:Columns:{environment} is '{column}', which isn't one of the columns ({string.Join(", ", ColumnNames)}).";
            }
        }

        foreach (var column in app.Columns.GroupBy(c => c.Value, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            yield return $"{at}:Columns puts {string.Join(" and ", column.Select(c => c.Key))} in the same column, '{column.Key}'. A column holds one environment.";
        }

        // Problems with the shared viewers were already reported above, once.
        var settings = For(id, app);
        settings.Viewers = app.Viewers;
        foreach (var problem in settings.Validate())
        {
            yield return Localize(problem, id);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,62}$")]
    private static partial Regex ApplicationId();

    [GeneratedRegex(@"\bControlPlane:(Environments|Viewers|Auth|WorkingDirectory|DriftCheckInterval|Cli)\b")]
    private static partial Regex SettingName();
}

/// <summary>One application: an AppHost deployed with Deployify, and who may do what with it.</summary>
public sealed class ApplicationOptions
{
    /// <summary>The name shown. Default: the application's ID.</summary>
    public string? Name { get; set; }

    /// <summary>Where its source is, as shown under the name (<c>acme/shop</c>). Only shown.</summary>
    public string? Repository { get; set; }

    /// <summary>
    /// The AppHost directory that holds <c>deployify-state.json</c>, in a checkout of this application.
    /// Keep it checked out at the commit you deploy from.
    /// </summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>The program that runs the CLI for this application, when it needs another version than the rest.</summary>
    public string? Cli { get; set; }

    /// <summary>Arguments put before every command, with <see cref="Cli"/>.</summary>
    public List<string> CliArgs { get; set; } = [];

    /// <summary>
    /// Environment variables only this application's CLI runs get: its registry and target
    /// credentials. No other application's runs see them.
    /// </summary>
    public Dictionary<string, string> EnvironmentVariables { get; set; } = [];

    /// <summary>Overrides <see cref="MultiControlPlaneOptions.DriftCheckInterval"/>.</summary>
    public TimeSpan? DriftCheckInterval { get; set; }

    /// <summary>Which column an environment goes in when it isn't named like one, e.g. <c>"production": "prod"</c>.</summary>
    public Dictionary<string, string> Columns { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Who may see this application. Its deployers and approvers always may. Empty: <see cref="MultiControlPlaneOptions.Viewers"/>.</summary>
    public List<string> Viewers { get; set; } = [];

    /// <summary>Per-environment rules, the same as the single-application control plane's. An environment not listed is view-only.</summary>
    public Dictionary<string, EnvironmentPolicy> Environments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
