using System;
using System.Collections.Generic;

namespace Deployify.ControlPlane.Options;

/// <summary>The <c>ControlPlane</c> section of the configuration.</summary>
public sealed class ControlPlaneOptions
{
    public const string Section = "ControlPlane";

    /// <summary>
    /// The AppHost directory that holds <c>deployify-state.json</c>: where environments, their
    /// state backends and the manifest come from, and where the Deployify CLI runs. Keep it checked
    /// out at the commit you deploy from.
    /// </summary>
    public string WorkingDirectory { get; set; } = "";

    /// <summary>The program that runs the Deployify CLI: <c>deployify</c> (the global tool) by default.</summary>
    public string Cli { get; set; } = "deployify";

    /// <summary>Arguments put before every command, e.g. <c>["tool", "run", "deployify"]</c> with <c>Cli</c> set to <c>dotnet</c>.</summary>
    public List<string> CliArgs { get; set; } = [];

    /// <summary>
    /// The control plane's own address, e.g. <c>https://deploy.acme.internal</c>. Release records
    /// link to their request with it (<c>DEPLOYIFY_RUN_URL</c>). Without it, the address the
    /// request was made from is used.
    /// </summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Where the pages connect to the SignalR hub from the server, when that differs from the
    /// address the browser uses (behind a reverse proxy, say). Default: the page's own address.
    /// </summary>
    public string? HubUrl { get; set; }

    /// <summary>How often deployment state (locks, releases, drift results) is read.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often to run <c>deployify drift --all --no-notify</c> for the details of what drifted.
    /// Off when not set: the status recorded by your own scheduled drift checks is still shown.
    /// <c>--no-notify</c> sends no alerts and leaves that recorded status alone.
    /// </summary>
    public TimeSpan? DriftCheckInterval { get; set; }

    /// <summary>How long one CLI command of a run may take before it is stopped.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>How many release records per environment the history page and the counts look at.</summary>
    public int HistoryLimit { get; set; } = 50;

    /// <summary>
    /// Per-environment rules, keyed by environment name. An environment not listed is view-only:
    /// it is shown, but nobody can make requests for it.
    /// </summary>
    public Dictionary<string, EnvironmentPolicy> Environments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Who may open the control plane and see every environment, request and run output:
    /// <c>user:&lt;id&gt;</c>, <c>role:&lt;name&gt;</c> or <c>*</c> entries. The deployers and approvers
    /// of any environment may always open it. Empty: everyone who can sign in.
    /// </summary>
    public List<string> Viewers { get; set; } = [];

    public ControlPlaneAuthOptions Auth { get; set; } = new();

    public EnvironmentPolicy Policy(string environment)
        => Environments.TryGetValue(environment, out var policy) ? policy : EnvironmentPolicy.ViewOnly;

    /// <summary>What is wrong with the access rules; empty when nothing is. Checked at startup.</summary>
    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Auth.UserIdClaimType))
        {
            yield return "ControlPlane:Auth:UserIdClaimType must name the claim with each user's ID, such as sub or oid.";
        }

        foreach (var problem in EnvironmentPolicy.CheckEntries(Viewers, allowEveryone: true))
        {
            yield return $"ControlPlane:Viewers: {problem}";
        }

        foreach (var (name, policy) in Environments)
        {
            var at = $"ControlPlane:Environments:{name}";
            if (policy.RequiredApprovals < 0)
            {
                yield return $"{at}:RequiredApprovals can't be negative.";
            }
            else if (policy.RequiredApprovals > 0 && policy.Approvers.Count == 0)
            {
                yield return $"{at} needs {policy.RequiredApprovals} approval(s) but lists no Approvers, so no request could ever run. " +
                             "Add Approvers, or set RequiredApprovals to 0 to let requests run without approval.";
            }

            foreach (var problem in EnvironmentPolicy.CheckEntries(policy.Deployers, allowEveryone: true))
            {
                yield return $"{at}:Deployers: {problem}";
            }

            foreach (var problem in EnvironmentPolicy.CheckEntries(policy.Approvers, allowEveryone: false))
            {
                yield return $"{at}:Approvers: {problem}";
            }
        }
    }
}

/// <summary>Who may do what in one environment.</summary>
public sealed class EnvironmentPolicy
{
    /// <summary>The environment this one is promoted from (e.g. staging for prod): sets the order and the default source.</summary>
    public string? PromoteFrom { get; set; }

    /// <summary>How many approvals a request needs before it runs. 0: it runs as soon as it is made, so it has to be set on purpose.</summary>
    public int RequiredApprovals { get; set; } = 1;

    /// <summary>
    /// Who may make requests besides the approvers: <c>user:&lt;id&gt;</c> for one user (the
    /// <see cref="ControlPlaneAuthOptions.UserIdClaimType"/> claim), <c>role:&lt;name&gt;</c> for
    /// everyone with that role or group, or <c>*</c> for every signed-in user. Empty: only approvers.
    /// </summary>
    public List<string> Deployers { get; set; } = [];

    /// <summary>
    /// Who may approve requests and release the environment's lock: <c>user:&lt;id&gt;</c> or
    /// <c>role:&lt;name&gt;</c> entries. Approvers may also make requests, but never approve their own.
    /// </summary>
    public List<string> Approvers { get; set; } = [];

    /// <summary>Pass <c>--require-signature</c> to promote, apply and rollback.</summary>
    public bool RequireSignature { get; set; }

    /// <summary>An environment the configuration doesn't list: shown, but nobody can make requests for it.</summary>
    public static EnvironmentPolicy ViewOnly { get; } = new() { IsViewOnly = true };

    /// <summary>True for an environment the configuration doesn't list.</summary>
    public bool IsViewOnly { get; private init; }

    /// <summary>Entries that aren't <c>user:&lt;id&gt;</c>, <c>role:&lt;name&gt;</c> or (where allowed) <c>*</c>.</summary>
    public static IEnumerable<string> CheckEntries(IEnumerable<string> entries, bool allowEveryone)
    {
        foreach (var raw in entries)
        {
            var entry = raw?.Trim() ?? "";
            if (entry == Security.Actor.Everyone)
            {
                if (!allowEveryone)
                {
                    yield return "'*' isn't allowed: approvers must be named users or roles.";
                }
            }
            else if (!(Has(entry, Security.Actor.UserPrefix) || Has(entry, Security.Actor.RolePrefix)))
            {
                yield return $"'{raw}' must be user:<id>, role:<name>{(allowEveryone ? " or *" : "")}. " +
                             "A user is named by their ID (the ControlPlane:Auth:UserIdClaimType claim), not by a user name, " +
                             "which some identity providers let people change.";
            }
        }

        static bool Has(string entry, string prefix)
            => entry.Length > prefix.Length && entry.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               entry[prefix.Length..].Trim().Length > 0;
    }
}

public enum AuthMode
{
    /// <summary>Sign in with an OpenID Connect provider (Entra ID, Okta, Keycloak, GitHub via Dex, …).</summary>
    OpenIdConnect,

    /// <summary>
    /// Everyone is <see cref="ControlPlaneAuthOptions.DevelopmentUser"/>, without signing in. Refused
    /// unless the app runs in the Development environment.
    /// </summary>
    Development
}

/// <summary>The <c>ControlPlane:Auth</c> section.</summary>
public sealed class ControlPlaneAuthOptions
{
    public AuthMode Mode { get; set; } = AuthMode.OpenIdConnect;

    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public List<string> Scopes { get; set; } = ["openid", "profile"];

    /// <summary>
    /// The claim with each user's ID, which <c>user:</c> entries name and which tells the requester
    /// apart from the approvers. Use one the user can't change: <c>sub</c> (the default), or
    /// <c>oid</c> with Entra ID, whose value is the user's Object ID.
    /// </summary>
    public string UserIdClaimType { get; set; } = "sub";

    /// <summary>The claim with the name shown for a user. Only shown; access never depends on it.</summary>
    public string NameClaimType { get; set; } = "preferred_username";

    /// <summary>The claim that holds roles or groups, for <c>role:</c> entries.</summary>
    public string RoleClaimType { get; set; } = "roles";

    public string DevelopmentUser { get; set; } = "developer";

    public List<string> DevelopmentRoles { get; set; } = [];
}
