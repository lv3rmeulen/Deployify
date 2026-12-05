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

    /// <summary>Per-environment rules, keyed by environment name. An environment not listed has <see cref="EnvironmentPolicy"/>'s defaults.</summary>
    public Dictionary<string, EnvironmentPolicy> Environments { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ControlPlaneAuthOptions Auth { get; set; } = new();

    public EnvironmentPolicy Policy(string environment)
        => Environments.TryGetValue(environment, out var policy) ? policy : new EnvironmentPolicy();
}

/// <summary>Who may do what in one environment.</summary>
public sealed class EnvironmentPolicy
{
    /// <summary>The environment this one is promoted from (e.g. staging for prod): sets the order and the default source.</summary>
    public string? PromoteFrom { get; set; }

    /// <summary>How many approvals a request needs before it runs. 0: it runs as soon as it is made.</summary>
    public int RequiredApprovals { get; set; }

    /// <summary>
    /// Who may make requests: user names, or <c>role:name</c> for everyone with that role. Empty:
    /// every signed-in user. Approvers may always make requests.
    /// </summary>
    public List<string> Deployers { get; set; } = [];

    /// <summary>Who may approve requests and release the environment's lock, in the same form as <see cref="Deployers"/>.</summary>
    public List<string> Approvers { get; set; } = [];

    /// <summary>Pass <c>--require-signature</c> to promote and apply.</summary>
    public bool RequireSignature { get; set; }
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

    /// <summary>The claim that holds the user name that <see cref="EnvironmentPolicy.Approvers"/> lists.</summary>
    public string NameClaimType { get; set; } = "preferred_username";

    /// <summary>The claim that holds roles or groups, for <c>role:</c> entries.</summary>
    public string RoleClaimType { get; set; } = "roles";

    public string DevelopmentUser { get; set; } = "developer";

    public List<string> DevelopmentRoles { get; set; } = [];
}
